// oss.switcher: Caps Lock перепечатывает набранный текст в другой раскладке.
// Сборка: build.cmd (компилятор уже есть в Windows, ставить ничего не нужно).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program
{
    const string AppName = "oss.switcher";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const int MaxBuffer = 1000;

    // Метка на наших собственных нажатиях, чтобы хук их пропускал.
    static readonly IntPtr OwnInput = new IntPtr(0x43415053);

    // Состояние набора. Хук живёт в своём потоке, поэтому доступ под замком.
    static readonly object Sync = new object();
    static readonly StringBuilder Buffer = new StringBuilder();
    static IntPtr bufferLayout;     // раскладка, в которой набран буфер
    static IntPtr bufferWindow;     // окно, в котором набран буфер
    static bool converted;          // буфер уже сконвертирован: повторный Caps вернёт назад
    static bool maybeSelection;     // было действие, похожее на выделение текста

    static volatile bool enabled = true;
    static bool capsHeld;
    static Native.POINT mouseDown;
    static uint lastClickTime;
    static Native.HookProc keyProc, mouseProc; // ссылки держим, чтобы их не собрал GC
    static Control ui;

    [STAThread]
    static void Main()
    {
        bool first;
        using (new Mutex(true, "oss.switcher_SingleInstance", out first))
        {
            if (!first) return;

            Application.EnableVisualStyles();
            ui = new Control();
            ui.CreateControl();
            IntPtr handle = ui.Handle; // создаём окно в этом потоке для BeginInvoke

            if (Control.IsKeyLocked(Keys.CapsLock))
                Send(Key(Native.VK_CAPITAL, false), Key(Native.VK_CAPITAL, true));

            // Отдельный поток: пока мы ждём буфер обмена, хук не должен тормозить ввод.
            var hookThread = new Thread(HookThread);
            hookThread.IsBackground = true;
            hookThread.Start();

            using (NotifyIcon tray = CreateTray())
            {
                Application.Run();
                tray.Visible = false;
            }
        }
    }

    // ---------- Трей ----------

    static NotifyIcon CreateTray()
    {
        var menu = new ContextMenuStrip();

        var on = new ToolStripMenuItem("Включено");
        on.Checked = true;
        on.CheckOnClick = true;
        on.CheckedChanged += delegate { enabled = on.Checked; Reset(); };

        var auto = new ToolStripMenuItem("Запускать вместе с Windows");
        auto.Click += delegate
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (key.GetValue(AppName) == null)
                    key.SetValue(AppName, "\"" + Application.ExecutablePath + "\"");
                else
                    key.DeleteValue(AppName, false);
            }
        };
        menu.Opening += delegate
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey))
                auto.Checked = key != null && key.GetValue(AppName) != null;
        };

        var help = new ToolStripMenuItem("Справка");
        help.Click += delegate
        {
            MessageBox.Show(
                "Caps Lock: переключить всё, что набрано подряд\n" +
                "Shift + Caps Lock: только последнее слово\n" +
                "Caps Lock с выделенным текстом: переключить выделенное\n" +
                "Caps Lock ещё раз: вернуть как было\n" +
                "Ctrl + Caps Lock: обычный Caps Lock", AppName);
        };

        var exit = new ToolStripMenuItem("Выход");
        exit.Click += delegate { Application.Exit(); };

        menu.Items.AddRange(new ToolStripItem[] { on, auto, help, new ToolStripSeparator(), exit });

        var tray = new NotifyIcon();
        tray.Icon = DrawIcon();
        tray.Text = "oss.switcher: Caps Lock меняет раскладку текста";
        tray.ContextMenuStrip = menu;
        tray.Visible = true;
        return tray;
    }

    static Icon DrawIcon()
    {
        using (var bmp = new Bitmap(32, 32))
        {
            using (Graphics g = Graphics.FromImage(bmp))
            using (var font = new Font("Segoe UI", 19, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var back = new SolidBrush(Color.FromArgb(37, 99, 235)))
            {
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                g.FillRectangle(back, 0, 0, 32, 32);
                var format = new StringFormat(StringFormat.GenericTypographic);
                format.Alignment = StringAlignment.Center;
                format.LineAlignment = StringAlignment.Center;
                g.DrawString("Aя", font, Brushes.White, new RectangleF(0, 0, 32, 32), format);
            }
            return Icon.FromHandle(bmp.GetHicon());
        }
    }

    // ---------- Перехват ввода ----------

    static void HookThread()
    {
        keyProc = OnKey;
        mouseProc = OnMouse;
        IntPtr module = Native.GetModuleHandle(null);
        IntPtr keyHook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, keyProc, module, 0);
        IntPtr mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, mouseProc, module, 0);
        if (keyHook == IntPtr.Zero || mouseHook == IntPtr.Zero)
        {
            MessageBox.Show("Не удалось перехватить клавиатуру.", AppName);
            Environment.Exit(1);
        }
        Application.Run();
    }

    static IntPtr OnKey(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var k = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.KBDLLHOOKSTRUCT));
            if (k.extra != OwnInput)
            {
                int msg = wParam.ToInt32();
                bool down = msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN;
                if (k.vk == Native.VK_CAPITAL)
                {
                    if (OnCaps(down)) return new IntPtr(1);
                }
                else if (down && enabled)
                {
                    lock (Sync) Track(k);
                }
            }
        }
        return Native.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    // Возвращает true, если нажатие нужно скрыть от системы.
    static bool OnCaps(bool down)
    {
        if (!down)
        {
            bool ours = capsHeld;
            capsHeld = false;
            return ours;
        }
        if (capsHeld) return true; // автоповтор при удержании
        if (!enabled || IsDown(Native.VK_CONTROL)) return false; // обычный Caps Lock
        capsHeld = true;
        bool wordOnly = IsDown(Native.VK_SHIFT);
        ui.BeginInvoke((MethodInvoker)delegate { Switch(wordOnly); });
        return true;
    }

    // Запоминает набранные символы, чтобы потом их перепечатать.
    static void Track(Native.KBDLLHOOKSTRUCT k)
    {
        uint vk = k.vk;
        // Shift, Ctrl, Alt, Win сами по себе ничего не меняют
        if ((vk >= 0x10 && vk <= 0x12) || (vk >= 0xA0 && vk <= 0xA5) || vk == 0x5B || vk == 0x5C) return;

        bool shift = IsDown(Native.VK_SHIFT), ctrl = IsDown(Native.VK_CONTROL), alt = IsDown(Native.VK_MENU);
        bool win = IsDown(0x5B) || IsDown(0x5C);
        bool altGr = ctrl && alt;

        if (win || (ctrl != alt))
        {
            Reset();
            // Ctrl+A и Ctrl+Shift+стрелки выделяют текст
            maybeSelection = ctrl && !win && (vk == 'A' || (shift && IsNavigation(vk)));
            return;
        }
        if (vk == Native.VK_BACK)
        {
            if (Buffer.Length > 0) Buffer.Length--;
            maybeSelection = false;
            return;
        }
        if (IsNavigation(vk))
        {
            Reset();
            maybeSelection = shift;
            return;
        }

        IntPtr window = Native.GetForegroundWindow();
        IntPtr layout = CurrentLayout(window);
        // Состояние Caps Lock спрашиваем у Windows: свой счётчик сбивается при автоповторе
        // и когда Caps Lock нажат в окне, которое нам не видно.
        bool caps = (Native.GetKeyState(Native.VK_CAPITAL) & 1) != 0;
        string s = Layouts.KeyToText(vk, k.scan, shift, caps, altGr, layout);
        if (s.Length == 0 || char.IsControl(s[0]))
        {
            if (vk == 0x0D || vk == 0x09 || vk == 0x1B || vk == 0x2E) Reset(); // Enter, Tab, Esc, Delete
            return;
        }

        if (converted || window != bufferWindow || layout != bufferLayout || Buffer.Length >= MaxBuffer) Reset();
        maybeSelection = false;
        bufferWindow = window;
        bufferLayout = layout;
        Buffer.Append(s);
    }

    static IntPtr OnMouse(int code, IntPtr wParam, IntPtr lParam)
    {
        int msg = wParam.ToInt32();
        if (code >= 0 && msg != Native.WM_MOUSEMOVE)
        {
            var m = (Native.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.MSLLHOOKSTRUCT));
            if (msg == Native.WM_LBUTTONDOWN)
            {
                bool doubleClick = m.time - lastClickTime <= (uint)SystemInformation.DoubleClickTime;
                bool shift = IsDown(Native.VK_SHIFT);
                lastClickTime = m.time;
                mouseDown = m.pt;
                lock (Sync) { Reset(); maybeSelection = doubleClick || shift; }
            }
            else if (msg == Native.WM_LBUTTONUP)
            {
                if (Math.Abs(m.pt.x - mouseDown.x) > 4 || Math.Abs(m.pt.y - mouseDown.y) > 4)
                    lock (Sync) maybeSelection = true;
            }
        }
        return Native.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    static bool IsNavigation(uint vk) { return vk >= 0x21 && vk <= 0x28; } // PgUp..Down

    static bool IsDown(int vk) { return (Native.GetAsyncKeyState(vk) & 0x8000) != 0; }

    static void Reset()
    {
        lock (Sync)
        {
            Buffer.Length = 0;
            converted = false;
            maybeSelection = false;
        }
    }

    // ---------- Переключение ----------

    static void Switch(bool wordOnly)
    {
        IntPtr window = Native.GetForegroundWindow();
        string text;
        IntPtr from;
        bool trySelection;
        lock (Sync)
        {
            if (window != bufferWindow) Buffer.Length = 0;
            text = Buffer.ToString();
            from = bufferLayout;
            trySelection = maybeSelection;
        }

        if (text.Length == 0)
        {
            if (trySelection && SwitchSelection(window)) return;
            SetLayout(window, Layouts.Next(CurrentLayout(window))); // менять нечего, просто раскладка
            return;
        }

        if (wordOnly)
        {
            int start = text.TrimEnd(' ').LastIndexOf(' ') + 1;
            text = text.Substring(start);
        }

        IntPtr to = Layouts.Next(from);
        string result = Layouts.Convert(text, from, to);

        var input = new List<Native.INPUT>();
        for (int i = 0; i < text.Length; i++)
        {
            input.Add(Key(Native.VK_BACK, false));
            input.Add(Key(Native.VK_BACK, true));
        }
        foreach (char c in result)
        {
            input.Add(Unicode(c, false));
            input.Add(Unicode(c, true));
        }
        Send(input.ToArray());
        SetLayout(window, to);
        Remember(result, to, window);
    }

    static bool SwitchSelection(IntPtr window)
    {
        // В консоли Ctrl+C прервёт программу, поэтому там выделение не трогаем.
        string cls = ClassName(window);
        if (cls == "ConsoleWindowClass" || cls == "CASCADIA_HOSTING_WINDOW_CLASS" || cls == "mintty" || cls == "PuTTY")
            return false;

        // Сначала читаем выделение напрямую, минуя буфер обмена.
        string text = Selection.Read();
        // Копию по Ctrl+C делает сама программа, и скрыть её от журнала нельзя.
        // Поэтому при включённом журнале этот запасной способ не используем.
        if (text.Length == 0 && ClipboardHistoryOn()) return false;

        DataObject saved = SaveClipboard();
        if (IsDown(Native.VK_SHIFT))
            Send(Key(0xA0, true), Key(0xA1, true)); // иначе получится Ctrl+Shift+C

        bool copied = false;
        if (text.Length == 0)
        {
            uint sequence = Native.GetClipboardSequenceNumber();
            SendCtrl('C');
            for (int i = 0; i < 40 && Native.GetClipboardSequenceNumber() == sequence; i++) Thread.Sleep(10);
            if (Native.GetClipboardSequenceNumber() == sequence) return false; // ничего не выделено
            copied = true;
            Thread.Sleep(30);
        }

        bool done = false;
        try
        {
            if (copied) text = Clipboard.GetText();
            if (text.Length > 0)
            {
                IntPtr from = Layouts.Detect(text, CurrentLayout(window));
                IntPtr to = Layouts.Next(from);
                string result = Layouts.Convert(text, from, to);
                Clipboard.SetDataObject(HideFromHistory(new DataObject(DataFormats.UnicodeText, result)), true, 5, 20);
                SendCtrl('V');
                SetLayout(window, to);
                if (result.Length <= MaxBuffer && result.IndexOfAny(new[] { '\r', '\n', '\t' }) < 0)
                    Remember(result, to, window);
                else
                    Reset();
                done = true;
                Thread.Sleep(300); // даём программе время вставить текст
            }
        }
        catch (ExternalException) { } // буфер обмена занят другой программой
        try
        {
            // Прежнее содержимое в журнале уже есть, второй раз его туда не пишем.
            if (saved != null) Clipboard.SetDataObject(HideFromHistory(saved), true, 5, 20);
            else Clipboard.Clear();
        }
        catch (ExternalException) { }
        return done;
    }

    // Стандартные метки Windows: не показывать в журнале (Win+V) и не синхронизировать.
    static DataObject HideFromHistory(DataObject data)
    {
        foreach (string format in new[] { "ExcludeClipboardContentFromMonitorProcessing",
                                          "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
            data.SetData(format, new System.IO.MemoryStream(new byte[4])); // DWORD 0
        return data;
    }

    static bool ClipboardHistoryOn()
    {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Clipboard"))
        {
            if (key == null) return false;
            foreach (string name in new[] { "EnableClipboardHistory", "EnableCloudClipboard" })
            {
                object value = key.GetValue(name);
                if (value is int && (int)value != 0) return true;
            }
            return false;
        }
    }
    // После этого повторный Caps Lock вернёт текст обратно.
    static void Remember(string text, IntPtr layout, IntPtr window)
    {
        lock (Sync)
        {
            Buffer.Length = 0;
            Buffer.Append(text);
            bufferLayout = layout;
            bufferWindow = window;
            converted = true;
            maybeSelection = false;
        }
    }

    static DataObject SaveClipboard()
    {
        try
        {
            IDataObject data = Clipboard.GetDataObject();
            if (data == null) return null;
            var copy = new DataObject();
            bool any = false;
            foreach (string format in data.GetFormats(false))
            {
                try
                {
                    object value = data.GetData(format, false);
                    if (value != null) { copy.SetData(format, value); any = true; }
                }
                catch (Exception) { } // формат, который нельзя скопировать, пропускаем
            }
            return any ? copy : null;
        }
        catch (ExternalException) { return null; }
    }

    // ---------- Окна и раскладки ----------

    static IntPtr CurrentLayout(IntPtr window)
    {
        // У классической консоли раскладку знает только её IME-окно.
        if (ClassName(window) == "ConsoleWindowClass")
        {
            IntPtr ime = Native.ImmGetDefaultIMEWnd(window);
            if (ime != IntPtr.Zero) window = ime;
        }
        uint pid;
        return Native.GetKeyboardLayout(Native.GetWindowThreadProcessId(window, out pid));
    }

    static void SetLayout(IntPtr window, IntPtr layout)
    {
        uint pid;
        var info = new Native.GUITHREADINFO();
        info.size = Marshal.SizeOf(typeof(Native.GUITHREADINFO));
        IntPtr target = window;
        if (Native.GetGUIThreadInfo(Native.GetWindowThreadProcessId(window, out pid), ref info) && info.focus != IntPtr.Zero)
            target = info.focus;
        Native.PostMessage(target, Native.WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, layout);
    }

    static string ClassName(IntPtr window)
    {
        var sb = new StringBuilder(256);
        Native.GetClassName(window, sb, sb.Capacity);
        return sb.ToString();
    }

    // ---------- Отправка нажатий ----------

    static Native.INPUT Key(int vk, bool up)
    {
        var i = new Native.INPUT();
        i.type = 1;
        i.ki.vk = (ushort)vk;
        i.ki.scan = (ushort)Native.MapVirtualKeyEx((uint)vk, 0, IntPtr.Zero);
        i.ki.flags = up ? 2u : 0u;
        i.ki.extra = OwnInput;
        return i;
    }

    static Native.INPUT Unicode(char c, bool up)
    {
        var i = new Native.INPUT();
        i.type = 1;
        i.ki.scan = c;
        i.ki.flags = 4u | (up ? 2u : 0u);
        i.ki.extra = OwnInput;
        return i;
    }

    static void SendCtrl(char key)
    {
        Send(Key(Native.VK_CONTROL, false), Key(key, false), Key(key, true), Key(Native.VK_CONTROL, true));
    }

    static void Send(params Native.INPUT[] input)
    {
        Native.SendInput((uint)input.Length, input, Marshal.SizeOf(typeof(Native.INPUT)));
    }
}

// Чтение выделенного текста через UI Automation, без буфера обмена.
static class Selection
{
    public static string Read()
    {
        // Чужая программа может зависнуть, поэтому ждём ответа ограниченное время.
        string text = "";
        var thread = new Thread(delegate ()
        {
            try { text = ReadFrom(AutomationElement.FocusedElement); }
            catch (Exception) { } // программа не поддерживает UI Automation
        });
        thread.IsBackground = true;
        thread.Start();
        return thread.Join(700) ? text : "";
    }

    public static string ReadFrom(AutomationElement element)
    {
        // Текст может отдавать не сам элемент с фокусом, а его родитель.
        for (int depth = 0; element != null && depth < 5; depth++)
        {
            object pattern;
            if (element.TryGetCurrentPattern(TextPattern.Pattern, out pattern))
            {
                TextPatternRange[] ranges = ((TextPattern)pattern).GetSelection();
                string text = ranges.Length == 1 ? ranges[0].GetText(-1) : "";
                if (text.Length > 0)
                    return text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
            }
            element = TreeWalker.ControlViewWalker.GetParent(element);
        }
        return "";
    }
}

// Соответствие символов между установленными в Windows раскладками.
static class Layouts
{
    struct Place { public uint Scan; public bool Shift; }

    static readonly Dictionary<IntPtr, Dictionary<char, Place>> Maps = new Dictionary<IntPtr, Dictionary<char, Place>>();

    static IntPtr[] Installed()
    {
        var list = new IntPtr[Native.GetKeyboardLayoutList(0, null)];
        Native.GetKeyboardLayoutList(list.Length, list);

        // Windows иногда держит в сеансе лишние раскладки, которых нет в настройках языка.
        var languages = new HashSet<int>();
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Keyboard Layout\Preload"))
        {
            if (key != null)
                foreach (string name in key.GetValueNames())
                {
                    uint id;
                    if (uint.TryParse(key.GetValue(name) as string, System.Globalization.NumberStyles.HexNumber, null, out id))
                        languages.Add((int)(id & 0xFFFF));
                }
        }
        IntPtr[] configured = Array.FindAll(list, h => languages.Contains((int)(h.ToInt64() & 0xFFFF)));
        return configured.Length >= 2 ? configured : list;
    }

    public static IntPtr Next(IntPtr layout)
    {
        IntPtr[] all = Installed();
        return all[(Array.IndexOf(all, layout) + 1) % all.Length];
    }

    // Раскладка, в которой есть больше всего букв этого текста.
    public static IntPtr Detect(string text, IntPtr current)
    {
        IntPtr best = current;
        int bestScore = Score(text, current);
        foreach (IntPtr layout in Installed())
        {
            int score = Score(text, layout);
            if (score > bestScore) { best = layout; bestScore = score; }
        }
        return best;
    }

    static int Score(string text, IntPtr layout)
    {
        int n = 0;
        Dictionary<char, Place> map = Map(layout);
        foreach (char c in text)
            if (char.IsLetter(c) && map.ContainsKey(c)) n++;
        return n;
    }

    public static string Convert(string text, IntPtr from, IntPtr to)
    {
        Dictionary<char, Place> map = Map(from);
        var result = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            Place p;
            string s = map.TryGetValue(c, out p) ? ScanToText(p.Scan, p.Shift, to) : "";
            result.Append(s.Length == 1 ? s[0] : c);
        }
        return result.ToString();
    }

    static Dictionary<char, Place> Map(IntPtr layout)
    {
        Dictionary<char, Place> map;
        if (Maps.TryGetValue(layout, out map)) return map;
        map = new Dictionary<char, Place>();
        for (int shift = 0; shift < 2; shift++)
        {
            for (uint scan = 0x02; scan <= 0x56; scan++)
            {
                if (scan > 0x35 && scan != 0x56) continue; // только основной блок клавиш
                string s = ScanToText(scan, shift == 1, layout);
                if (s.Length != 1 || char.IsControl(s[0]) || map.ContainsKey(s[0])) continue;
                Place p;
                p.Scan = scan;
                p.Shift = shift == 1;
                map.Add(s[0], p);
            }
        }
        Maps[layout] = map;
        return map;
    }

    static string ScanToText(uint scan, bool shift, IntPtr layout)
    {
        uint vk = Native.MapVirtualKeyEx(scan, 1, layout);
        return vk == 0 ? "" : KeyToText(vk, scan, shift, false, false, layout);
    }

    public static string KeyToText(uint vk, uint scan, bool shift, bool caps, bool altGr, IntPtr layout)
    {
        var state = new byte[256];
        if (shift) state[Native.VK_SHIFT] = 0x80;
        if (caps) state[Native.VK_CAPITAL] = 1;
        if (altGr) { state[Native.VK_CONTROL] = 0x80; state[Native.VK_MENU] = 0x80; }
        var sb = new StringBuilder(8);
        // Флаг 4: не менять состояние клавиатуры системы
        int n = Native.ToUnicodeEx(vk, scan, state, sb, sb.Capacity, 4, layout);
        return n > 0 ? sb.ToString(0, Math.Min(n, sb.Length)) : "";
    }
}

static class Native
{
    public const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
    public const int WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104;
    public const int WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202;
    public const uint WM_INPUTLANGCHANGEREQUEST = 0x50;
    public const int VK_BACK = 0x08, VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_CAPITAL = 0x14;

    public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct KBDLLHOOKSTRUCT { public uint vk, scan, flags, time; public IntPtr extra; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT { public POINT pt; public uint data, flags, time; public IntPtr extra; }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT { public ushort vk, scan; public uint flags, time; public IntPtr extra; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT { public int dx, dy; public uint data, flags, time; public IntPtr extra; }

    [StructLayout(LayoutKind.Explicit)]
    public struct INPUT
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public KEYBDINPUT ki;
        [FieldOffset(8)] public MOUSEINPUT mi; // задаёт правильный размер структуры (x64)
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GUITHREADINFO
    {
        public int size, flags;
        public IntPtr active, focus, capture, menuOwner, moveSize, caret;
        public int left, top, right, bottom;
    }

    [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] public static extern short GetKeyState(int vk);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll")] public static extern IntPtr GetKeyboardLayout(uint thread);
    [DllImport("user32.dll")] public static extern int GetKeyboardLayoutList(int count, [Out] IntPtr[] list);
    [DllImport("user32.dll")] public static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr window, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr window, StringBuilder name, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int ToUnicodeEx(uint vk, uint scan, byte[] state, StringBuilder buffer, int size, uint flags, IntPtr layout);
    [DllImport("user32.dll")] public static extern uint MapVirtualKeyEx(uint code, uint type, IntPtr layout);
    [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint count, INPUT[] input, int size);
    [DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();
    [DllImport("imm32.dll")] public static extern IntPtr ImmGetDefaultIMEWnd(IntPtr window);
}

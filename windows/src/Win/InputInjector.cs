using static CardputerRemote.Win.Native;

namespace CardputerRemote.Win;

/// Windows-side modifier keys (what a Cardputer modifier becomes on the PC).
[Flags]
public enum WinMods { None = 0, Shift = 1, Ctrl = 2, Alt = 4, Win = 8 }

/// Converts Cardputer input (USB-HID usage codes + modifier mask) into SendInput events.
///
/// Modifier mapping (Cardputer key -> Windows key):
///   Aa / Shift -> Shift      ctrl -> Ctrl      opt -> Windows key      alt (sent as Cmd) -> Alt
///   fn -> not a key: selects the fn layer (see FnTranslate).
public sealed class WinInputInjector : IInputInjector
{
    private readonly object _lock = new();
    private Mods _held;                          // sticky modifiers currently pressed (without Fn)
    private readonly HashSet<int> _buttonsDown = new();
    private double _accX, _accY, _wheelX, _wheelY;

    public bool UnicodeTyping { get; set; }
    public bool HasPermission => true;
    public bool IsDragging { get { lock (_lock) return _buttonsDown.Count > 0; } }

    public PointD CursorLocation => GetCursorPos(out var p) ? new PointD(p.X, p.Y) : new PointD(0, 0);

    // ------------------------------------------------------------------ tables

    public const ushort VK_BACK = 0x08, VK_TAB = 0x09, VK_RETURN = 0x0D, VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12,
        VK_PAUSE = 0x13, VK_CAPITAL = 0x14, VK_ESCAPE = 0x1B, VK_SPACE = 0x20, VK_PRIOR = 0x21, VK_NEXT = 0x22, VK_END = 0x23,
        VK_HOME = 0x24, VK_LEFT = 0x25, VK_UP = 0x26, VK_RIGHT = 0x27, VK_DOWN = 0x28, VK_SNAPSHOT = 0x2C, VK_INSERT = 0x2D,
        VK_DELETE = 0x2E, VK_HELP = 0x2F, VK_LWIN = 0x5B, VK_APPS = 0x5D, VK_NUMPAD0 = 0x60, VK_MULTIPLY = 0x6A, VK_ADD = 0x6B,
        VK_SUBTRACT = 0x6D, VK_DECIMAL = 0x6E, VK_DIVIDE = 0x6F, VK_F1 = 0x70, VK_F11 = 0x7A, VK_F12 = 0x7B, VK_F13 = 0x7C,
        VK_NUMLOCK = 0x90, VK_SCROLL = 0x91, VK_LSHIFT = 0xA0, VK_LCONTROL = 0xA2, VK_LMENU = 0xA4,
        VK_VOLUME_MUTE = 0xAD, VK_VOLUME_DOWN = 0xAE, VK_VOLUME_UP = 0xAF, VK_MEDIA_NEXT_TRACK = 0xB0, VK_MEDIA_PREV_TRACK = 0xB1,
        VK_MEDIA_STOP = 0xB2, VK_MEDIA_PLAY_PAUSE = 0xB3,
        VK_OEM_1 = 0xBA, VK_OEM_PLUS = 0xBB, VK_OEM_COMMA = 0xBC, VK_OEM_MINUS = 0xBD, VK_OEM_PERIOD = 0xBE, VK_OEM_2 = 0xBF,
        VK_OEM_3 = 0xC0, VK_OEM_4 = 0xDB, VK_OEM_5 = 0xDC, VK_OEM_6 = 0xDD, VK_OEM_7 = 0xDE, VK_OEM_102 = 0xE2;

    /// HID usage -> Windows virtual key (US layout positions).
    public static readonly Dictionary<int, ushort> HidToVk = BuildVkTable();

    private static Dictionary<int, ushort> BuildVkTable()
    {
        var m = new Dictionary<int, ushort>();
        for (int i = 0; i < 26; i++) m[0x04 + i] = (ushort)('A' + i);                // a..z
        for (int i = 0; i < 9; i++) m[0x1E + i] = (ushort)('1' + i);                 // 1..9
        m[0x27] = (ushort)'0';
        m[0x28] = VK_RETURN; m[0x29] = VK_ESCAPE; m[0x2A] = VK_BACK; m[0x2B] = VK_TAB; m[0x2C] = VK_SPACE;
        m[0x2D] = VK_OEM_MINUS; m[0x2E] = VK_OEM_PLUS; m[0x2F] = VK_OEM_4; m[0x30] = VK_OEM_6; m[0x31] = VK_OEM_5;
        m[0x32] = VK_OEM_5; m[0x33] = VK_OEM_1; m[0x34] = VK_OEM_7; m[0x35] = VK_OEM_3; m[0x36] = VK_OEM_COMMA;
        m[0x37] = VK_OEM_PERIOD; m[0x38] = VK_OEM_2; m[0x39] = VK_CAPITAL;
        for (int i = 0; i < 12; i++) m[0x3A + i] = (ushort)(VK_F1 + i);              // F1..F12
        m[0x46] = VK_SNAPSHOT; m[0x47] = VK_SCROLL; m[0x48] = VK_PAUSE;
        m[0x49] = VK_INSERT; m[0x4A] = VK_HOME; m[0x4B] = VK_PRIOR; m[0x4C] = VK_DELETE; m[0x4D] = VK_END; m[0x4E] = VK_NEXT;
        m[0x4F] = VK_RIGHT; m[0x50] = VK_LEFT; m[0x51] = VK_DOWN; m[0x52] = VK_UP;
        m[0x53] = VK_NUMLOCK; m[0x54] = VK_DIVIDE; m[0x55] = VK_MULTIPLY; m[0x56] = VK_SUBTRACT; m[0x57] = VK_ADD; m[0x58] = VK_RETURN;
        for (int i = 0; i < 9; i++) m[0x59 + i] = (ushort)(VK_NUMPAD0 + 1 + i);      // keypad 1..9
        m[0x62] = VK_NUMPAD0; m[0x63] = VK_DECIMAL; m[0x64] = VK_OEM_102; m[0x65] = VK_APPS;
        for (int i = 0; i < 12; i++) m[0x68 + i] = (ushort)(VK_F13 + i);             // F13..F24
        m[0x75] = VK_HELP;
        m[0x7F] = VK_VOLUME_MUTE; m[0x80] = VK_VOLUME_UP; m[0x81] = VK_VOLUME_DOWN;
        return m;
    }

    /// US layout characters for unicode typing mode: usage -> (plain, shifted)
    public static readonly Dictionary<int, (string, string)> HidToChar = BuildCharTable();

    private static Dictionary<int, (string, string)> BuildCharTable()
    {
        var m = new Dictionary<int, (string, string)>();
        for (int i = 0; i < 26; i++) { var c = ((char)('a' + i)).ToString(); m[0x04 + i] = (c, c.ToUpperInvariant()); }
        string d = "1234567890", s = "!@#$%^&*()";
        for (int i = 0; i < 10; i++) m[0x1E + i] = (d[i].ToString(), s[i].ToString());
        m[0x2C] = (" ", " "); m[0x2D] = ("-", "_"); m[0x2E] = ("=", "+"); m[0x2F] = ("[", "{"); m[0x30] = ("]", "}");
        m[0x31] = ("\\", "|"); m[0x33] = (";", ":"); m[0x34] = ("'", "\""); m[0x35] = ("`", "~"); m[0x36] = (",", "<");
        m[0x37] = (".", ">"); m[0x38] = ("/", "?");
        return m;
    }

    private static bool IsExtended(ushort vk) => vk is VK_PRIOR or VK_NEXT or VK_END or VK_HOME or VK_LEFT or VK_UP or VK_RIGHT or VK_DOWN
        or VK_INSERT or VK_DELETE or VK_LWIN or 0x5C /* RWIN */ or VK_APPS or VK_DIVIDE or VK_NUMLOCK or VK_SNAPSHOT
        or 0xA3 /* RCONTROL */ or 0xA5 /* RMENU */
        or (>= 0xA6 and <= 0xB7);   // browser / volume / media / launch keys

    private static WinMods ToWin(Mods m)
    {
        var w = WinMods.None;
        if (m.HasFlag(Mods.Shift)) w |= WinMods.Shift;
        if (m.HasFlag(Mods.Ctrl)) w |= WinMods.Ctrl;
        if (m.HasFlag(Mods.Opt)) w |= WinMods.Win;
        if (m.HasFlag(Mods.Cmd)) w |= WinMods.Alt;
        return w;
    }

    private static readonly (WinMods flag, ushort vk)[] ModOrder =
        { (WinMods.Ctrl, VK_LCONTROL), (WinMods.Alt, VK_LMENU), (WinMods.Win, VK_LWIN), (WinMods.Shift, VK_LSHIFT) };

    // ------------------------------------------------------------------ raw events

    private static INPUT Key(ushort vk, bool down)
    {
        uint flags = down ? 0 : KEYEVENTF_KEYUP;
        if (IsExtended(vk)) flags |= KEYEVENTF_EXTENDEDKEY;
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC), dwFlags = flags } },
        };
    }

    private static INPUT Unicode(char c, bool down) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = c, dwFlags = KEYEVENTF_UNICODE | (down ? 0 : KEYEVENTF_KEYUP) } },
    };

    private static INPUT Mouse(uint flags, int dx = 0, int dy = 0, int data = 0) => new()
    {
        type = INPUT_MOUSE,
        U = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = unchecked((uint)data), dwFlags = flags } },
    };

    private static void Send(List<INPUT> list)
    {
        if (list.Count == 0) return;
        SendInput((uint)list.Count, list.ToArray(), InputSize);
    }

    private static void Send(params INPUT[] arr)
    {
        if (arr.Length == 0) return;
        SendInput((uint)arr.Length, arr, InputSize);
    }

    /// Presses `vk` with `mods` (only the ones not already held), then releases them in reverse order.
    private void TapWithMods(ushort vk, WinMods mods)
    {
        var heldWin = ToWin(_held);
        var extra = ModOrder.Where(m => mods.HasFlag(m.flag) && !heldWin.HasFlag(m.flag)).ToList();
        var list = new List<INPUT>();
        foreach (var m in extra) list.Add(Key(m.vk, true));
        list.Add(Key(vk, true));
        list.Add(Key(vk, false));
        for (int i = extra.Count - 1; i >= 0; i--) list.Add(Key(extra[i].vk, false));
        Send(list);
    }

    // ------------------------------------------------------------------ keys

    public void SetHeldModifiers(Mods mods)
    {
        lock (_lock)
        {
            var newW = ToWin(mods & ~Mods.Fn);
            var curW = ToWin(_held);
            var list = new List<INPUT>();
            foreach (var (flag, vk) in ModOrder)
                if (curW.HasFlag(flag) != newW.HasFlag(flag)) list.Add(Key(vk, newW.HasFlag(flag)));
            Send(list);
            _held = mods & ~Mods.Fn;
        }
    }

    public void KeyTap(int hidUsage, Mods mods)
    {
        lock (_lock)
        {
            var all = _held | mods;
            if (all.HasFlag(Mods.Fn) && FnTranslate(hidUsage, all)) return;

            // Unicode mode: layout-independent typing of plain characters.
            if (UnicodeTyping && (all & (Mods.Ctrl | Mods.Opt | Mods.Cmd | Mods.Fn)) == 0 && HidToChar.TryGetValue(hidUsage, out var pair))
            {
                TypeTextLocked(all.HasFlag(Mods.Shift) ? pair.Item2 : pair.Item1);
                return;
            }
            if (!HidToVk.TryGetValue(hidUsage, out var vk)) return;
            TapWithMods(vk, ToWin(all & ~Mods.Fn));
        }
    }

    /// The fn ("Globe") layer. Returns true if handled.
    private bool FnTranslate(int usage, Mods mods)
    {
        var rest = ToWin(mods & ~Mods.Fn);
        switch (usage)
        {
            case 0x52: TapWithMods(VK_PRIOR, rest); return true;      // fn+up    -> Page Up
            case 0x51: TapWithMods(VK_NEXT, rest); return true;       // fn+down  -> Page Down
            case 0x50: TapWithMods(VK_HOME, rest); return true;       // fn+left  -> Home
            case 0x4F: TapWithMods(VK_END, rest); return true;        // fn+right -> End
            case 0x2A: TapWithMods(VK_DELETE, rest); return true;     // fn+bksp  -> Delete
            case 0x35: TapWithMods(VK_ESCAPE, rest); return true;     // fn+`     -> Esc
            case >= 0x1E and <= 0x27: TapWithMods((ushort)(VK_F1 + usage - 0x1E), rest); return true;   // fn+1..0 -> F1..F10
            case 0x2D: TapWithMods(VK_F11, rest); return true;        // fn+-     -> F11
            case 0x2E: TapWithMods(VK_F12, rest); return true;        // fn+=     -> F12
            case 0x09: TapWithMods(VK_F11, rest); return true;        // Globe+F  -> full screen (F11)
            case 0x08: TapWithMods(VK_OEM_PERIOD, WinMods.Win); return true;   // Globe+E -> emoji panel (Win+.)
            default:
                // Globe+<key> on the Mac -> Win+<key> here (Win+A quick settings, Win+N notifications, Win+D desktop...).
                if (HidToVk.TryGetValue(usage, out var vk)) { TapWithMods(vk, rest | WinMods.Win); return true; }
                return false;
        }
    }

    /// Press a combination like "ctrl+shift+esc", "win+d", "alt+f4". "cmd" means Ctrl (Mac habits).
    public bool Combo(string spec)
    {
        var mods = WinMods.None;
        ushort? key = null;
        foreach (var raw in spec.ToLowerInvariant().Split('+', StringSplitOptions.TrimEntries))
        {
            switch (raw)
            {
                case "": if (spec.EndsWith("++")) key = VK_OEM_PLUS; break;
                case "ctrl": case "control": case "^": case "cmd": case "command": mods |= WinMods.Ctrl; break;
                case "alt": case "opt": case "option": mods |= WinMods.Alt; break;
                case "shift": mods |= WinMods.Shift; break;
                case "win": case "windows": case "super": case "meta": case "start": case "globe": case "fn": mods |= WinMods.Win; break;
                default: key = NamedKey(raw); if (key == null) return false; break;
            }
        }
        lock (_lock)
        {
            if (key == null)
            {
                if (mods == WinMods.Win) { TapVk(VK_LWIN); return true; }   // "win" alone opens Start
                return false;
            }
            TapWithMods(key.Value, mods);
        }
        return true;
    }

    public static ushort? NamedKey(string n)
    {
        switch (n)
        {
            case "space": case "spc": return VK_SPACE;
            case "enter": case "return": return VK_RETURN;
            case "tab": return VK_TAB;
            case "esc": case "escape": return VK_ESCAPE;
            case "backspace": case "bksp": case "bs": return VK_BACK;
            case "delete": case "del": case "fwddel": return VK_DELETE;
            case "insert": case "ins": return VK_INSERT;
            case "up": return VK_UP; case "down": return VK_DOWN; case "left": return VK_LEFT; case "right": return VK_RIGHT;
            case "home": return VK_HOME; case "end": return VK_END;
            case "pgup": case "pageup": return VK_PRIOR; case "pgdn": case "pagedown": return VK_NEXT;
            case "prtsc": case "printscreen": case "print": return VK_SNAPSHOT;
            case "menu": case "apps": case "context": return VK_APPS;
            case "capslock": case "caps": return VK_CAPITAL;
            case "pause": case "break": return VK_PAUSE;
            case "volup": return VK_VOLUME_UP; case "voldown": return VK_VOLUME_DOWN; case "mute": return VK_VOLUME_MUTE;
            case "play": case "playpause": return VK_MEDIA_PLAY_PAUSE; case "next": return VK_MEDIA_NEXT_TRACK; case "prev": return VK_MEDIA_PREV_TRACK;
            case "minus": case "-": return VK_OEM_MINUS;
            case "plus": case "equal": case "=": return VK_OEM_PLUS;
            case "[": return VK_OEM_4; case "]": return VK_OEM_6; case "\\": return VK_OEM_5; case ";": return VK_OEM_1;
            case "'": return VK_OEM_7; case "`": return VK_OEM_3; case ",": return VK_OEM_COMMA; case ".": return VK_OEM_PERIOD; case "/": return VK_OEM_2;
        }
        if (n.Length >= 2 && n[0] == 'f' && int.TryParse(n.AsSpan(1), out int f) && f >= 1 && f <= 24) return (ushort)(VK_F1 + f - 1);
        if (n.Length == 1)
        {
            char c = n[0];
            if (c >= 'a' && c <= 'z') return (ushort)char.ToUpperInvariant(c);
            if (c >= '0' && c <= '9') return c;
        }
        return null;
    }

    /// Taps a single virtual key (media keys, Win key...).
    public void TapVk(ushort vk)
    {
        lock (_lock) Send(Key(vk, true), Key(vk, false));
    }

    public void GlobeTap()
    {
        // The Mac Globe key has no Windows twin; the Windows key (Start) is the closest system key.
        lock (_lock) Send(Key(VK_LWIN, true), Key(VK_LWIN, false));
    }

    public void TypeText(string text) { lock (_lock) TypeTextLocked(text); }

    private static void TypeTextLocked(string text)
    {
        var list = new List<INPUT>(64);
        void Flush(bool pause) { Send(list); list.Clear(); if (pause) Thread.Sleep(2); }
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r') { if (i + 1 < text.Length && text[i + 1] == '\n') continue; c = '\n'; }
            if (c == '\n') { list.Add(Key(VK_RETURN, true)); list.Add(Key(VK_RETURN, false)); }
            else if (c == '\t') { list.Add(Key(VK_TAB, true)); list.Add(Key(VK_TAB, false)); }
            else if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                // Both halves go down, then both up, so the target composes one WM_CHAR pair.
                char lo = text[++i];
                list.Add(Unicode(c, true)); list.Add(Unicode(lo, true)); list.Add(Unicode(c, false)); list.Add(Unicode(lo, false));
            }
            else { list.Add(Unicode(c, true)); list.Add(Unicode(c, false)); }
            if (list.Count >= 32) Flush(text.Length > 16);
        }
        Flush(false);
    }

    // ------------------------------------------------------------------ mouse

    public void MoveMouse(double dx, double dy)
    {
        lock (_lock)
        {
            // Keep fractional remainders so slow air-mouse motion is not lost.
            _accX += dx; _accY += dy;
            int mx = (int)Math.Truncate(_accX), my = (int)Math.Truncate(_accY);
            _accX -= mx; _accY -= my;
            if (mx == 0 && my == 0) return;
            if (!GetCursorPos(out var cur)) return;
            var target = ClampToScreens(new POINT { X = cur.X + mx, Y = cur.Y + my }, cur);
            MoveAbsolute(target.X, target.Y);
        }
    }

    /// Like the Mac: a point that is on no monitor is clamped into the monitor under the cursor.
    private static POINT ClampToScreens(POINT p, POINT cur)
    {
        if (MonitorFromPoint(p, MONITOR_DEFAULTTONULL) != IntPtr.Zero) return p;
        var h = MonitorFromPoint(cur, MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFOEX>(), szDevice = "" };
        if (h == IntPtr.Zero || !GetMonitorInfo(h, ref mi)) return cur;
        var r = mi.rcMonitor;
        return new POINT { X = Math.Clamp(p.X, r.Left, r.Right - 1), Y = Math.Clamp(p.Y, r.Top, r.Bottom - 1) };
    }

    /// Absolute move on the virtual desktop. Absolute (not relative) so Windows pointer
    /// acceleration / "enhance pointer precision" does not distort the Cardputer's own acceleration.
    private static void MoveAbsolute(int x, int y)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN)), vh = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        // Windows maps normalized n to pixel floor(n * size / 65536): aim at the pixel centre.
        int nx = (int)Math.Clamp(Math.Round((x - vx + 0.5) * 65536.0 / vw), 0, 65535);
        int ny = (int)Math.Clamp(Math.Round((y - vy + 0.5) * 65536.0 / vh), 0, 65535);
        Send(Mouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, nx, ny));
    }

    private static uint ButtonFlag(int b, bool down) => b switch
    {
        0 => down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP,
        1 => down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP,
        _ => down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP,
    };

    public void MouseButton(int button, bool down)
    {
        if (button < 0 || button > 2) return;
        lock (_lock)
        {
            if (down) { if (!_buttonsDown.Add(button)) return; }
            else { if (!_buttonsDown.Remove(button)) return; }
            // Windows itself turns quick successive downs into double/triple clicks (GetDoubleClickTime).
            Send(Mouse(ButtonFlag(button, down)));
        }
    }

    public void Click(int button, int count)
    {
        if (button < 0 || button > 2) return;
        lock (_lock)
        {
            var list = new List<INPUT>();
            if (_buttonsDown.Remove(button)) list.Add(Mouse(ButtonFlag(button, false)));
            for (int i = 0; i < Math.Clamp(count, 1, 3); i++) { list.Add(Mouse(ButtonFlag(button, true))); list.Add(Mouse(ButtonFlag(button, false))); }
            Send(list);
        }
    }

    /// Mac units are scroll "pixels" (the Cardputer sends 21..102 per press); one wheel notch
    /// (WHEEL_DELTA = 120) scrolls about 3 lines = ~50 px, so 1 px = 2.4 wheel units.
    /// Positive dy = scroll up (like a wheel turned away); positive dx = scroll left (Mac wheel2).
    private const double WheelPerPixel = WHEEL_DELTA / 50.0;

    public void Scroll(double dx, double dy)
    {
        lock (_lock)
        {
            double x = dx, y = dy;
            if (_held.HasFlag(Mods.Shift) && x == 0) { x = y; y = 0; }   // Shift + wheel = horizontal
            _wheelY += y * WheelPerPixel;
            _wheelX += -x * WheelPerPixel;                             // HWHEEL positive = right
            int wy = (int)Math.Truncate(_wheelY), wx = (int)Math.Truncate(_wheelX);
            _wheelY -= wy; _wheelX -= wx;
            var list = new List<INPUT>();
            if (wy != 0) list.Add(Mouse(MOUSEEVENTF_WHEEL, data: wy));
            if (wx != 0) list.Add(Mouse(MOUSEEVENTF_HWHEEL, data: wx));
            Send(list);
        }
    }

    // ------------------------------------------------------------------ media

    public enum Media { VolUp, VolDown, Mute, Play, Next, Prev, Stop }

    public void MediaKey(Media m) => TapVk(m switch
    {
        Media.VolUp => VK_VOLUME_UP,
        Media.VolDown => VK_VOLUME_DOWN,
        Media.Mute => VK_VOLUME_MUTE,
        Media.Play => VK_MEDIA_PLAY_PAUSE,
        Media.Next => VK_MEDIA_NEXT_TRACK,
        Media.Prev => VK_MEDIA_PREV_TRACK,
        _ => VK_MEDIA_STOP,
    });

    /// Safety: release everything (on disconnect).
    public void ReleaseAll()
    {
        lock (_lock)
        {
            var list = new List<INPUT>();
            foreach (var b in _buttonsDown) list.Add(Mouse(ButtonFlag(b, false)));
            _buttonsDown.Clear();
            Send(list);
        }
        SetHeldModifiers(Mods.None);
    }
}

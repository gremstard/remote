using WebRemote.Server;
using static WebRemote.WinApp.Native;

namespace WebRemote.WinApp;

/// <summary>Injects keyboard/mouse input with SendInput. Tracks what it pressed so it can release everything.</summary>
sealed class SendInputSink : IInputSink
{
    readonly Func<IReadOnlyList<MonitorInfo>> _monitors;
    readonly Action<string> _log;
    readonly object _lock = new();
    readonly HashSet<string> _keysDown = new();
    readonly HashSet<MouseButton> _buttonsDown = new();
    int _lastErrorLogTick;

    /// <summary>true: relative moves are converted to absolute moves from the current cursor position (1:1, unaffected by
    /// Windows pointer speed/"Enhance pointer precision"). false: raw relative MOUSEEVENTF_MOVE (needed by games using raw input).</summary>
    public volatile bool PreciseRelative = true;

    public SendInputSink(Func<IReadOnlyList<MonitorInfo>> monitors, Action<string> log)
    {
        _monitors = monitors; _log = log;
        if (InputSize != (IntPtr.Size == 8 ? 40 : 28)) log($"WARNING: INPUT struct size {InputSize} is unexpected");
    }

    static readonly (KeyModifiers Mod, string Left, string Right)[] ModKeys =
    {
        (KeyModifiers.Ctrl, "ControlLeft", "ControlRight"),
        (KeyModifiers.Shift, "ShiftLeft", "ShiftRight"),
        (KeyModifiers.Alt, "AltLeft", "AltRight"),
        (KeyModifiers.Meta, "MetaLeft", "MetaRight"),
    };
    static bool IsModifier(string code) => ModKeys.Any(m => m.Left == code || m.Right == code);

    public void Key(string code, bool down, KeyModifiers mods)
    {
        if (!KeyMap.TryGet(code, out var def)) { _log($"Unmapped key code: {code}"); return; }
        lock (_lock)
        {
            var list = new List<INPUT>(8);
            if (down && !IsModifier(code))
            {
                // Bring modifier state in line with what the browser reported (a modifier keydown can be lost,
                // e.g. pressed before the page had focus, or synthesized combos).
                foreach (var (mod, l, r) in ModKeys)
                {
                    bool want = mods.HasFlag(mod);
                    bool held = _keysDown.Contains(l) || _keysDown.Contains(r);
                    if (want && !held) { AddKey(list, l, true); _keysDown.Add(l); }
                    else if (!want && held)
                    {
                        if (_keysDown.Remove(l)) AddKey(list, l, false);
                        if (_keysDown.Remove(r)) AddKey(list, r, false);
                    }
                }
            }
            if (down) _keysDown.Add(code);
            else if (!_keysDown.Remove(code)) { /* key-up for a key we never pressed: still send (harmless) */ }
            AddKey(list, code, down);
            Send(list);
        }
    }

    static void AddKey(List<INPUT> list, string code, bool down)
    {
        if (!KeyMap.TryGet(code, out var d)) return;
        var ki = new KEYBDINPUT();
        uint flags = down ? 0 : KEYEVENTF_KEYUP;
        if (d.Extended) flags |= KEYEVENTF_EXTENDEDKEY;
        if (d.VkOnly) { ki.wVk = d.Vk; ki.wScan = d.Scan; }
        else { ki.wVk = 0; ki.wScan = d.Scan; flags |= KEYEVENTF_SCANCODE; }
        ki.dwFlags = flags;
        list.Add(new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = ki } });
    }

    public void MouseMoveRelative(int dx, int dy)
    {
        if (PreciseRelative && GetCursorPos(out var p))
        {
            MoveAbsoluteVirtual(p.X + dx, p.Y + dy);
            return;
        }
        Send(new INPUT { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, dwFlags = MOUSEEVENTF_MOVE } } });
    }

    public void MouseMoveAbsolute(int monitorIndex, double x, double y)
    {
        var mon = _monitors().FirstOrDefault(m => m.Index == monitorIndex);
        if (mon == null) return;
        int px = mon.X + (int)Math.Round(x * (mon.Width - 1));
        int py = mon.Y + (int)Math.Round(y * (mon.Height - 1));
        MoveAbsoluteVirtual(px, py);
    }

    void MoveAbsoluteVirtual(int px, int py)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(2, GetSystemMetrics(SM_CXVIRTUALSCREEN)), vh = Math.Max(2, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        px = Math.Clamp(px, vx, vx + vw - 1); py = Math.Clamp(py, vy, vy + vh - 1);
        // Normalized 0..65535 over the whole virtual desktop.
        int nx = (int)Math.Round((px - vx) * 65535.0 / (vw - 1));
        int ny = (int)Math.Round((py - vy) * 65535.0 / (vh - 1));
        Send(new INPUT { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT {
            dx = nx, dy = ny, dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK } } });
    }

    public void MouseButton(MouseButton button, bool down)
    {
        uint flags; uint data = 0;
        switch (button)
        {
            case Server.MouseButton.Left: flags = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP; break;
            case Server.MouseButton.Right: flags = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP; break;
            case Server.MouseButton.Middle: flags = down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP; break;
            case Server.MouseButton.Back: flags = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP; data = XBUTTON1; break;
            case Server.MouseButton.Forward: flags = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP; data = XBUTTON2; break;
            default: return;
        }
        lock (_lock) { if (down) _buttonsDown.Add(button); else _buttonsDown.Remove(button); }
        Send(new INPUT { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dwFlags = flags, mouseData = data } } });
    }

    public void Wheel(int dx, int dy)
    {
        var list = new List<INPUT>(2);
        if (dy != 0) list.Add(new INPUT { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_WHEEL, mouseData = unchecked((uint)dy) } } });
        if (dx != 0) list.Add(new INPUT { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_HWHEEL, mouseData = unchecked((uint)dx) } } });
        Send(list);
    }

    public void Text(string text)
    {
        lock (_lock)
        {
            ReleaseModifiersLocked(); // typed text must not combine with a held Ctrl/Alt/Win
            var list = new List<INPUT>(text.Length * 2);
            foreach (char c in text.Replace("\r\n", "\n").Replace('\r', '\n'))
            {
                if (c == '\n') { AddKey(list, "Enter", true); AddKey(list, "Enter", false); continue; }
                if (c == '\t') { AddKey(list, "Tab", true); AddKey(list, "Tab", false); continue; }
                if (char.IsControl(c)) continue;
                // Each UTF-16 unit (surrogate halves included) is sent as its own KEYEVENTF_UNICODE down/up.
                list.Add(new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE } } });
                list.Add(new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } } });
            }
            // Send in chunks so a long paste does not overflow the input queue; keep surrogate pairs together.
            const int chunk = 200;
            for (int i = 0; i < list.Count;)
            {
                int n = Math.Min(chunk, list.Count - i);
                var last = list[i + n - 1];
                if (i + n < list.Count && last.type == INPUT_KEYBOARD && char.IsHighSurrogate((char)last.u.ki.wScan)) n = Math.Min(n + 2, list.Count - i);
                Send(list.GetRange(i, n));
                i += n;
                if (i < list.Count) Thread.Sleep(5);
            }
        }
    }

    void ReleaseModifiersLocked()
    {
        var list = new List<INPUT>();
        foreach (var (_, l, r) in ModKeys)
        {
            if (_keysDown.Remove(l)) AddKey(list, l, false);
            if (_keysDown.Remove(r)) AddKey(list, r, false);
        }
        Send(list);
    }

    public void ReleaseAll()
    {
        lock (_lock)
        {
            var list = new List<INPUT>();
            foreach (var code in _keysDown.Where(c => !IsModifier(c)).ToList()) AddKey(list, code, false);
            foreach (var code in _keysDown.Where(IsModifier).ToList()) AddKey(list, code, false);
            _keysDown.Clear();
            Send(list);
            foreach (var b in _buttonsDown.ToList()) MouseButton(b, false);
            _buttonsDown.Clear();
        }
    }

    void Send(INPUT one) => Send(new List<INPUT> { one });
    void Send(List<INPUT> list)
    {
        if (list.Count == 0) return;
        var arr = list.ToArray();
        uint n = SendInput((uint)arr.Length, arr, InputSize);
        if (n != arr.Length && Environment.TickCount - _lastErrorLogTick > 5000)
        {
            _lastErrorLogTick = Environment.TickCount;
            _log($"SendInput blocked ({n}/{arr.Length}, error {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}). " +
                 "Input into elevated (admin) windows, UAC prompts and the lock screen is blocked by Windows unless Web Remote runs as admin.");
        }
    }
}

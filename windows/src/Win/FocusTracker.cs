using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using static CardputerRemote.Win.Native;

namespace CardputerRemote.Win;

/// Foreground window bounds, text caret and app name. Global = physical virtual-desktop pixels.
/// The caret lookup can involve cross-process MSAA calls (which can block on a hung app), so it runs
/// on its own thread and CaretBounds() returns the latest cached value without blocking the engine.
public sealed class WinFocusTracker : IFocusTracker, IDisposable
{
    private readonly object _lock = new();
    private RectD? _caret;
    private long _lastCaretAsk;               // TickCount64 of the last CaretBounds() call
    private readonly Thread _caretThread;
    private volatile bool _run = true;
    private readonly AutoResetEvent _wake = new(false);
    private uint _namePid;
    private string _name = "";

    public WinFocusTracker()
    {
        _caretThread = new Thread(CaretLoop) { IsBackground = true, Name = "caret" };
        _caretThread.SetApartmentState(ApartmentState.STA);
        _caretThread.Start();
    }

    public RectD? FrontWindowBounds()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || IsIconic(hwnd) || !IsWindowVisible(hwnd)) return null;
        var cls = ClassName(hwnd);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return null;   // desktop / taskbar
        RECT r;
        // Extended frame bounds exclude the invisible resize borders of Windows 10/11 windows.
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out r, Marshal.SizeOf<RECT>()) != 0 && !GetWindowRect(hwnd, out r)) return null;
        if (r.Width <= 80 || r.Height <= 60) return null;
        return new RectD(r.Left, r.Top, r.Width, r.Height);
    }

    public RectD? CaretBounds()
    {
        bool wasIdle;
        lock (_lock)
        {
            wasIdle = Environment.TickCount64 - _lastCaretAsk > 1500;
            _lastCaretAsk = Environment.TickCount64;
            if (wasIdle) _caret = Lookup();   // first ask after a pause: answer fresh (Win32 caret only, fast)
        }
        _wake.Set();
        lock (_lock) return _caret;
    }

    private void CaretLoop()
    {
        while (_run)
        {
            bool active;
            lock (_lock) active = Environment.TickCount64 - _lastCaretAsk < 2000;
            if (!active) { _wake.WaitOne(1000); continue; }
            RectD? r = null;
            try { r = Lookup(withMsaa: true); } catch { }
            lock (_lock) _caret = r;
            Thread.Sleep(80);
        }
    }

    private static RectD? Lookup(bool withMsaa = false)
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return null;
        uint tid = GetWindowThreadProcessId(fg, out _);
        var gti = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        if (GetGUIThreadInfo(tid, ref gti) && gti.hwndCaret != IntPtr.Zero)
        {
            var rc = gti.rcCaret;
            var tl = new POINT { X = rc.Left, Y = rc.Top };
            if (ClientToScreen(gti.hwndCaret, ref tl))
                return new RectD(tl.X, tl.Y, Math.Max(1, rc.Width), Math.Max(1, rc.Height));
        }
        if (!withMsaa) return null;
        // Chrome, Edge, Electron, Office... draw their own caret but expose it as OBJID_CARET.
        try
        {
            var target = gti.hwndFocus != IntPtr.Zero ? gti.hwndFocus : fg;
            var iid = IID_IAccessible;
            if (AccessibleObjectFromWindow(target, OBJID_CARET, ref iid, out var obj) == 0 && obj is IAccessibleMin acc)
            {
                try
                {
                    if (acc.accLocation(out int l, out int t, out int w, out int h, 0) == 0 && h > 0 && h < 400 && (l != 0 || t != 0))
                        return new RectD(l, t, Math.Max(1, w), h);
                }
                finally { Marshal.ReleaseComObject(acc); }
            }
        }
        catch { }
        return null;
    }

    public string FrontAppName()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return "-";
        GetWindowThreadProcessId(hwnd, out uint pid);
        lock (_lock) if (pid == _namePid && _name.Length > 0) return _name;
        string name = AppNameForPid(pid);
        lock (_lock) { _namePid = pid; _name = name; }
        return name;
    }

    internal static string AppNameForPid(uint pid)
    {
        string name = "";
        try
        {
            var path = ImagePath(pid);
            if (path != null)
            {
                var vi = FileVersionInfo.GetVersionInfo(path);
                name = (vi.FileDescription ?? "").Trim();
                if (name.Length == 0) name = Path.GetFileNameWithoutExtension(path);
            }
        }
        catch { }
        if (name.Length == 0)
        {
            try { using var p = Process.GetProcessById((int)pid); name = p.ProcessName; } catch { name = "-"; }
        }
        name = Engine.Ascii(name).Replace(' ', '_');   // the ST line is space separated
        return name.Length > 24 ? name[..24] : name;
    }

    internal static string? ImagePath(uint pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    internal static string ClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public void Dispose() { _run = false; _wake.Set(); }
}

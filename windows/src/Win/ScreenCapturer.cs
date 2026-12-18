using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using static CardputerRemote.Win.Native;

namespace CardputerRemote.Win;

/// One 32bpp top-down DIB section plus a GDI+ Bitmap that wraps the same memory (no copies).
internal sealed class CapturedFrame : ICapturedFrame, IDisposable
{
    public int Width { get; }
    public int Height { get; }
    public int Stride => Width * 4;
    public IntPtr Bits { get; }
    public IntPtr HBitmap { get; }
    public IntPtr MemDC { get; }
    /// GDI+ view of the pixels (Format32bppRgb, BGRX). Only touch while holding `Sync`.
    public Bitmap Bitmap { get; }
    public readonly object Sync = new();
    public volatile bool Disposed;

    public CapturedFrame(int w, int h)
    {
        Width = w; Height = h;
        var bih = new BITMAPINFOHEADER
        {
            biSize = 40, biWidth = w, biHeight = -h /* top-down */, biPlanes = 1, biBitCount = 32, biCompression = 0 /* BI_RGB */,
            biSizeImage = w * h * 4,
        };
        IntPtr screen = GetDC(IntPtr.Zero);
        try
        {
            MemDC = CreateCompatibleDC(screen);
            HBitmap = CreateDIBSection(screen, ref bih, 0 /* DIB_RGB_COLORS */, out var bits, IntPtr.Zero, 0);
            if (HBitmap == IntPtr.Zero || bits == IntPtr.Zero)
            {
                if (MemDC != IntPtr.Zero) DeleteDC(MemDC);
                throw new InvalidOperationException($"CreateDIBSection {w}x{h} failed ({Marshal.GetLastWin32Error()})");
            }
            Bits = bits;
            SelectObject(MemDC, HBitmap);
        }
        finally { ReleaseDC(IntPtr.Zero, screen); }
        // Rows of a 32bpp DIB are DWORD aligned already, so stride = w * 4.
        Bitmap = new Bitmap(w, h, w * 4, PixelFormat.Format32bppRgb, Bits);
    }

    public void Dispose()
    {
        lock (Sync)
        {
            if (Disposed) return;
            Disposed = true;
            Bitmap.Dispose();
            DeleteDC(MemDC);
            DeleteObject(HBitmap);
        }
    }
}

/// GDI BitBlt screen capture of one monitor on a background thread.
/// Triple buffered: one buffer handed out by LatestFrame() (untouched until the next call),
/// one holding the newest finished frame, one being written. No tearing, no copies.
public sealed class GdiScreenCapturer : IScreenCapturer
{
    private readonly object _lock = new();
    private readonly SemaphoreSlim _startStop = new(1, 1);
    private Thread? _thread;
    private volatile bool _run;
    private CapturedFrame[] _buffers = Array.Empty<CapturedFrame>();
    private readonly List<CapturedFrame> _retired = new();
    private CapturedFrame? _latest;     // newest complete frame, not yet handed out
    private CapturedFrame? _reading;    // handed out by LatestFrame()
    private DisplayInfo? _display;
    private volatile int _fps = 30;

    public DisplayInfo? Display { get { lock (_lock) return _display; } }
    public int DisplayCount { get { try { return Math.Max(1, Monitors().Count); } catch { return 1; } } }
    public event Action<string>? Error;

    internal sealed record Monitor(IntPtr Handle, RECT Rect, RECT Work, bool Primary, string Device);

    /// All monitors, primary first, then left-to-right / top-to-bottom.
    internal static List<Monitor> Monitors()
    {
        var list = new List<Monitor>();
        MonitorEnumProc cb = (h, _, _, _) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>(), szDevice = "" };
            if (GetMonitorInfo(h, ref mi))
                list.Add(new Monitor(h, mi.rcMonitor, mi.rcWork, (mi.dwFlags & MONITORINFOF_PRIMARY) != 0, mi.szDevice ?? ""));
            return true;
        };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, cb, IntPtr.Zero);
        GC.KeepAlive(cb);
        return list.OrderByDescending(m => m.Primary).ThenBy(m => m.Rect.Left).ThenBy(m => m.Rect.Top).ToList();
    }

    private static string FriendlyName(Monitor m, int index)
    {
        string name = "";
        try
        {
            var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (EnumDisplayDevices(m.Device, 0, ref dd, 0)) name = (dd.DeviceString ?? "").Trim();
        }
        catch { }
        if (name.Length == 0 || name.StartsWith("Generic", StringComparison.OrdinalIgnoreCase)) name = $"Display {index + 1}";
        name += $" {m.Rect.Width}x{m.Rect.Height}";
        if (m.Primary) name += " (main)";
        return Engine.Ascii(name);
    }

    public async Task StartAsync(int index, int fps)
    {
        await _startStop.WaitAsync().ConfigureAwait(false);
        try
        {
            StopThread();
            var mons = Monitors();
            if (mons.Count == 0) throw new InvalidOperationException("no monitors found");
            int idx = ((index % mons.Count) + mons.Count) % mons.Count;
            var m = mons[idx];
            int w = Math.Max(1, m.Rect.Width), h = Math.Max(1, m.Rect.Height);
            var display = new DisplayInfo
            {
                Name = FriendlyName(m, idx),
                Bounds = new RectD(m.Rect.Left, m.Rect.Top, w, h),
                PixelWidth = w, PixelHeight = h,
            };
            lock (_lock)
            {
                // Buffers retired one start ago can't be in use any more; the current generation might
                // still be referenced by an in-flight render, so it is only retired now (disposed next time).
                foreach (var b in _retired) b.Dispose();
                _retired.Clear();
                _retired.AddRange(_buffers);
                _buffers = new[] { new CapturedFrame(w, h), new CapturedFrame(w, h), new CapturedFrame(w, h) };
                _latest = null; _reading = null;
                _display = display;
                _fps = Math.Clamp(fps, 1, 60);
            }
            _run = true;
            var rect = m.Rect;
            _thread = new Thread(() => Loop(rect)) { IsBackground = true, Name = "capture", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }
        finally { _startStop.Release(); }
    }

    public async Task StopAsync()
    {
        await _startStop.WaitAsync().ConfigureAwait(false);
        try
        {
            StopThread();
            lock (_lock) { _display = null; _latest = null; }
        }
        finally { _startStop.Release(); }
    }

    private void StopThread()
    {
        _run = false;
        var t = _thread;
        _thread = null;
        if (t != null && t != Thread.CurrentThread) t.Join(3000);
    }

    public ICapturedFrame? LatestFrame()
    {
        lock (_lock)
        {
            if (_latest != null) { _reading = _latest; _latest = null; }
            return _reading is { Disposed: false } r ? r : null;
        }
    }

    private CapturedFrame? FreeBuffer()
    {
        lock (_lock)
        {
            foreach (var b in _buffers) if (b != _latest && b != _reading) return b;
            return null;
        }
    }

    private void Loop(RECT rect)
    {
        IntPtr screen = IntPtr.Zero;
        bool errorRaised = false;
        var sw = Stopwatch.StartNew();
        try
        {
            while (_run)
            {
                double interval = 1000.0 / _fps;
                double start = sw.Elapsed.TotalMilliseconds;
                var buf = FreeBuffer();
                if (buf != null)
                {
                    bool ok = false;
                    if (screen == IntPtr.Zero) screen = GetDC(IntPtr.Zero);
                    if (screen != IntPtr.Zero)
                    {
                        lock (buf.Sync)
                        {
                            if (!buf.Disposed)
                            {
                                // GetDC(NULL) addresses the whole virtual desktop in its own coordinates.
                                // No CAPTUREBLT: it makes the real mouse pointer flicker; the renderer draws its own cursor.
                                ok = BitBlt(buf.MemDC, 0, 0, buf.Width, buf.Height, screen, rect.Left, rect.Top, SRCCOPY);
                                GdiFlush();
                            }
                        }
                    }
                    if (ok)
                    {
                        lock (_lock) { if (_run) _latest = buf; }
                        errorRaised = false;
                    }
                    else
                    {
                        // Secure desktop (UAC / lock screen / Ctrl+Alt+Del) or a mode change: report once, keep retrying.
                        if (!errorRaised)
                        {
                            errorRaised = true;
                            try { Error?.Invoke("screen not readable (locked, UAC prompt or display change); retrying"); } catch { }
                        }
                        if (screen != IntPtr.Zero) { ReleaseDC(IntPtr.Zero, screen); screen = IntPtr.Zero; }
                        Sleep(500);
                        continue;
                    }
                }
                double spent = sw.Elapsed.TotalMilliseconds - start;
                Sleep(Math.Max(1, interval - spent));
            }
        }
        catch (Exception e)
        {
            try { Error?.Invoke("capture thread: " + e.Message); } catch { }
        }
        finally
        {
            if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen);
        }
    }

    private void Sleep(double ms)
    {
        // Sleep in small slices so Stop() is quick.
        long until = Environment.TickCount64 + (long)Math.Ceiling(ms);
        while (_run)
        {
            long left = until - Environment.TickCount64;
            if (left <= 0) break;
            Thread.Sleep((int)Math.Min(left, 50));
        }
    }
}

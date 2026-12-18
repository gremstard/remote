using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using WebRemote.Server;
using static WebRemote.WinApp.Native;

namespace WebRemote.WinApp;

/// <summary>Captures a monitor with GDI BitBlt (physical pixels; the process is Per-Monitor-V2 DPI aware),
/// draws the real mouse cursor in, scales with HighQualityBilinear and encodes JPEG.</summary>
sealed class GdiScreenSource : IScreenSource, IDisposable
{
    readonly object _lock = new();
    readonly ImageCodecInfo _jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
    Bitmap? _full, _scaled;
    readonly MemoryStream _ms = new();
    IReadOnlyList<MonitorInfo>? _cache; long _cacheTick;

    public IReadOnlyList<MonitorInfo> GetMonitors()
    {
        // Screen.AllScreens is cached by WinForms until display settings change; refresh our copy every 2 s.
        if (_cache != null && Environment.TickCount64 - _cacheTick < 2000) return _cache;
        var list = Screen.AllScreens
            .OrderByDescending(s => s.Primary).ThenBy(s => s.Bounds.X).ThenBy(s => s.Bounds.Y)
            .Select((s, i) => new MonitorInfo(i, s.DeviceName.TrimStart('\\', '.'), s.Bounds.X, s.Bounds.Y, s.Bounds.Width, s.Bounds.Height, s.Primary))
            .ToList();
        _cache = list; _cacheTick = Environment.TickCount64;
        return list;
    }

    public CapturedFrame? Capture(int monitorIndex, int maxWidth, int quality)
    {
        var mon = GetMonitors().FirstOrDefault(m => m.Index == monitorIndex) ?? GetMonitors().FirstOrDefault();
        if (mon == null) return null;
        lock (_lock)
        {
            if (_full == null || _full.Width != mon.Width || _full.Height != mon.Height)
            {
                _full?.Dispose();
                _full = new Bitmap(mon.Width, mon.Height, PixelFormat.Format32bppRgb);
            }
            using (var g = Graphics.FromImage(_full))
            {
                IntPtr dst = g.GetHdc();
                IntPtr src = GetDC(IntPtr.Zero);
                try
                {
                    // No CAPTUREBLT: on Windows 8+ the DWM-composited desktop already includes layered windows,
                    // and CAPTUREBLT makes the cursor flicker.
                    if (!BitBlt(dst, 0, 0, mon.Width, mon.Height, src, mon.X, mon.Y, SRCCOPY))
                        return null; // e.g. secure desktop (UAC prompt / lock screen)
                    DrawCursor(dst, mon);
                }
                finally { ReleaseDC(IntPtr.Zero, src); g.ReleaseHdc(dst); }
            }

            Bitmap outBmp = _full;
            if (maxWidth > 0 && mon.Width > maxWidth)
            {
                int w = maxWidth, h = Math.Max(1, (int)Math.Round(mon.Height * (double)maxWidth / mon.Width));
                if (_scaled == null || _scaled.Width != w || _scaled.Height != h)
                {
                    _scaled?.Dispose();
                    _scaled = new Bitmap(w, h, PixelFormat.Format24bppRgb);
                }
                using var g = Graphics.FromImage(_scaled);
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImage(_full, new Rectangle(0, 0, w, h), 0, 0, mon.Width, mon.Height, GraphicsUnit.Pixel);
                outBmp = _scaled;
            }

            _ms.SetLength(0);
            using (var ep = new EncoderParameters(1))
            {
                ep.Param[0] = new EncoderParameter(Encoder.Quality, (long)Math.Clamp(quality, 1, 100));
                outBmp.Save(_ms, _jpeg, ep);
            }
            return new CapturedFrame(_ms.ToArray(), outBmp.Width, outBmp.Height, mon.Width, mon.Height);
        }
    }

    static void DrawCursor(IntPtr hdc, MonitorInfo mon)
    {
        var ci = new CURSORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || (ci.flags & CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero) return;
        int hx = 0, hy = 0;
        if (GetIconInfo(ci.hCursor, out var ii))
        {
            hx = ii.xHotspot; hy = ii.yHotspot;
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
        }
        int x = ci.ptScreenPos.X - mon.X - hx, y = ci.ptScreenPos.Y - mon.Y - hy;
        if (x < -64 || y < -64 || x > mon.Width || y > mon.Height) return; // cursor is on another monitor
        DrawIconEx(hdc, x, y, ci.hCursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
    }

    public void Dispose() { lock (_lock) { _full?.Dispose(); _scaled?.Dispose(); } }
}

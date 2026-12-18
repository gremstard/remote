using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace CardputerRemote.Win;

/// A 240x135 rendered image. The UI copies it for the preview; always lock `Sync` when reading it.
public sealed class RenderedFrame : IRenderedFrame
{
    public RenderedFrame(Bitmap b) { Bitmap = b; }
    public Bitmap Bitmap { get; }
    public readonly object Sync = new();

    /// Thread-safe copy for the UI (GDI+ images must not be used from two threads at once).
    public Bitmap? CopyBitmap()
    {
        lock (Sync) { try { return new Bitmap(Bitmap); } catch { return null; } }
    }
}

/// Port of FrameRenderer.swift: crop the region, fit/fill/stretch into 240x135 (black bars),
/// box pre-reduce + high-quality bicubic for downscale (Lanczos-ish), bilinear for upscale,
/// color modes, unsharp mask, caret box and arrow cursor, then baseline JPEG without APPn/COM.
public sealed class GdiFrameRenderer : IFrameRenderer
{
    public const int OutW = 240, OutH = 135;

    // A small ring of output bitmaps: the engine only keeps the latest one as preview, so recycling
    // avoids a stream of finalizer-only native allocations at 30 fps.
    private readonly RenderedFrame[] _ring = Enumerable.Range(0, 4).Select(_ => new RenderedFrame(new Bitmap(OutW, OutH, PixelFormat.Format24bppRgb))).ToArray();
    private int _ringPos;
    private Bitmap? _pre;               // box-reduced intermediate
    private readonly ImageAttributes _edgeAttrs = new();
    private readonly ImageCodecInfo? _jpegCodec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

    public GdiFrameRenderer() { _edgeAttrs.SetWrapMode(WrapMode.TileFlipXY); }   // no half-transparent edges when resampling

    public IRenderedFrame? Render(ICapturedFrame frame, RenderRequest req)
    {
        if (frame is not CapturedFrame src) return null;
        lock (src.Sync)
        {
            if (src.Disposed) return null;
            try { return RenderLocked(src, req); }
            catch { return null; }
        }
    }

    private RenderedFrame RenderLocked(CapturedFrame src, RenderRequest req)
    {
        // region.integral ∩ frame; fall back to the whole frame when degenerate (as on the Mac).
        var r = req.Region;
        double x1 = Math.Floor(r.X), y1 = Math.Floor(r.Y), x2 = Math.Ceiling(r.MaxX), y2 = Math.Ceiling(r.MaxY);
        var region = new RectD(x1, y1, x2 - x1, y2 - y1).Intersect(new RectD(0, 0, src.Width, src.Height));
        if (region.W < 4 || region.H < 4) region = new RectD(0, 0, src.Width, src.Height);

        // Destination rect inside the 240x135 canvas.
        double dx = 0, dy = 0, dw = OutW, dh = OutH;
        if (req.Aspect == AspectMode.Fit)
        {
            double s = Math.Min(OutW / region.W, OutH / region.H);
            dw = Math.Max(1, Math.Round(region.W * s)); dh = Math.Max(1, Math.Round(region.H * s));
            dx = Math.Round((OutW - dw) / 2); dy = Math.Round((OutH - dh) / 2);
        }
        else if (req.Aspect == AspectMode.Fill)
        {
            // Crop the region to the panel's aspect (centered) so nothing is distorted.
            double target = (double)OutW / OutH;
            if (region.W / region.H > target) { double nw = region.H * target; region = new RectD(region.X + (region.W - nw) / 2, region.Y, nw, region.H); }
            else { double nh = region.W / target; region = new RectD(region.X, region.Y + (region.H - nh) / 2, region.W, nh); }
        }
        var dest = new Rectangle((int)dx, (int)dy, (int)dw, (int)dh);
        double sx = dw / region.W, sy = dh / region.H;

        var outFrame = _ring[_ringPos];
        _ringPos = (_ringPos + 1) % _ring.Length;
        lock (outFrame.Sync)
        {
            var bmp = outFrame.Bitmap;
            using (var g = Graphics.FromImage(bmp))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.Clear(Color.Black);
                g.PixelOffsetMode = PixelOffsetMode.Half;
                if (sx < 1 || sy < 1)
                {
                    // Integer box pre-reduction down to ~2x the target, then GDI+ HQ bicubic for the rest.
                    int k = (int)Math.Floor(Math.Min(region.W / dw, region.H / dh) / 2);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    if (k >= 2)
                    {
                        var pre = BoxReduce(src, (int)region.X, (int)region.Y, (int)region.W, (int)region.H, k, out int pw, out int ph);
                        g.DrawImage(pre, dest, 0, 0, pw, ph, GraphicsUnit.Pixel, _edgeAttrs);
                    }
                    else
                    {
                        g.DrawImage(src.Bitmap, dest, (float)region.X, (float)region.Y, (float)region.W, (float)region.H, GraphicsUnit.Pixel, _edgeAttrs);
                    }
                }
                else
                {
                    // Upscaling (deep zoom): bilinear keeps it crisp-ish, like the Mac.
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.DrawImage(src.Bitmap, dest, (float)region.X, (float)region.Y, (float)region.W, (float)region.H, GraphicsUnit.Pixel, _edgeAttrs);
                }
            }

            if (req.Color != ColorMode.Normal || req.Sharpen > 0) PostProcess(bmp, dest, req.Color, req.Sharpen);

            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                PointF Map(double px, double py) => new((float)(dest.X + (px - region.X) * sx), (float)(dest.Y + (py - region.Y) * sy));

                if (req.Caret is { } caret)
                {
                    var a = Map(caret.MinX, caret.MinY); var b = Map(caret.MaxX, caret.MaxY);
                    float rx = Math.Min(a.X, b.X) - 1, ry = Math.Min(a.Y, b.Y) - 1;
                    float rw = Math.Max(2, Math.Abs(b.X - a.X) + 2), rh = Math.Max(3, Math.Abs(b.Y - a.Y) + 2);
                    if (rx < OutW && ry < OutH && rx + rw > 0 && ry + rh > 0)
                    {
                        g.SmoothingMode = SmoothingMode.None;
                        using var pen = new Pen(Color.FromArgb(230, 255, 217, 0), 1);
                        g.DrawRectangle(pen, rx, ry, rw, rh);
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                    }
                }
                if (req.Cursor is { } c)
                {
                    var p = Map(c.X, c.Y);
                    if (p.X > -20 && p.X < OutW + 20 && p.Y > -20 && p.Y < OutH + 20) DrawCursor(g, p, req.CursorSize, req.Dragging);
                }
            }
        }
        return outFrame;
    }

    /// Classic arrow, tip at p, pointing up-left (same polygon as the Swift drawCursor; y grows down).
    private static void DrawCursor(Graphics g, PointF p, double size, bool dragging)
    {
        float s = (float)(size / 14.0);
        (float x, float y)[] shape = { (0, 0), (0, 14), (3.5f, 10.5f), (6, 16), (8.5f, 15), (6, 9.5f), (10.5f, 9.5f) };
        var pts = shape.Select(t => new PointF(p.X + t.x * s, p.Y + t.y * s)).ToArray();
        using var fill = new SolidBrush(dragging ? Color.FromArgb(255, 89, 77) : Color.White);
        using var pen = new Pen(Color.Black, Math.Max(1f, s * 1.3f)) { LineJoin = LineJoin.Round };
        g.FillPolygon(fill, pts);
        g.DrawPolygon(pen, pts);
    }

    /// Averages k x k blocks of the region into a reusable 32bpp bitmap (parallel, unsafe).
    private unsafe Bitmap BoxReduce(CapturedFrame src, int rx, int ry, int rw, int rh, int k, out int pw, out int ph)
    {
        pw = Math.Max(1, rw / k); ph = Math.Max(1, rh / k);
        if (_pre == null || _pre.Width < pw || _pre.Height < ph)
        {
            _pre?.Dispose();
            _pre = new Bitmap(Math.Max(pw, _pre?.Width ?? 0), Math.Max(ph, _pre?.Height ?? 0), PixelFormat.Format32bppRgb);
        }
        var data = _pre.LockBits(new Rectangle(0, 0, pw, ph), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            byte* srcBase = (byte*)src.Bits;
            int srcStride = src.Stride;
            byte* dstBase = (byte*)data.Scan0;
            int dstStride = data.Stride;
            int kk = k * k, w = pw, kLocal = k;
            Parallel.For(0, ph, oy =>
            {
                byte* drow = dstBase + (long)oy * dstStride;
                int syTop = ry + oy * kLocal;
                for (int ox = 0; ox < w; ox++)
                {
                    int b = 0, gg = 0, r = 0;
                    int sxLeft = (rx + ox * kLocal) * 4;
                    for (int j = 0; j < kLocal; j++)
                    {
                        byte* sp = srcBase + (long)(syTop + j) * srcStride + sxLeft;
                        for (int i = 0; i < kLocal; i++, sp += 4) { b += sp[0]; gg += sp[1]; r += sp[2]; }
                    }
                    byte* dp = drow + ox * 4;
                    dp[0] = (byte)(b / kk); dp[1] = (byte)(gg / kk); dp[2] = (byte)(r / kk); dp[3] = 255;
                }
            });
        }
        finally { _pre.UnlockBits(data); }
        return _pre;
    }

    /// Color modes (CIColorControls equivalents) + 3x3 unsharp mask, on the 240x135 output only.
    private static unsafe void PostProcess(Bitmap bmp, Rectangle dest, ColorMode mode, int sharpen)
    {
        dest.Intersect(new Rectangle(0, 0, OutW, OutH));
        if (dest.Width <= 0 || dest.Height <= 0) return;
        var data = bmp.LockBits(dest, ImageLockMode.ReadWrite, PixelFormat.Format24bppRgb);
        try
        {
            int w = dest.Width, h = dest.Height, stride = data.Stride;
            byte* p0 = (byte*)data.Scan0;
            if (mode != ColorMode.Normal)
            {
                for (int y = 0; y < h; y++)
                {
                    byte* p = p0 + y * stride;
                    for (int x = 0; x < w; x++, p += 3)
                    {
                        double b = p[0] / 255.0, g = p[1] / 255.0, r = p[2] / 255.0;
                        double l = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                        switch (mode)
                        {
                            case ColorMode.Grayscale: r = g = b = l; break;
                            case ColorMode.HighContrast: r = g = b = (l - 0.5) * 1.9 + 0.5 + 0.02; break;
                            case ColorMode.Invert: r = 1 - r; g = 1 - g; b = 1 - b; break;
                            case ColorMode.InvertGray: r = g = b = 1 - ((l - 0.5) * 1.35 + 0.5); break;
                            case ColorMode.Warm: r = r * 1.0 - 0.06; g = g * 0.86 - 0.06; b = b * 0.62 - 0.06; break;
                        }
                        p[0] = Clamp(b); p[1] = Clamp(g); p[2] = Clamp(r);
                    }
                }
            }
            if (sharpen > 0 && w >= 3 && h >= 3)
            {
                double amount = sharpen == 1 ? 0.45 : 1.0;
                var copy = new byte[stride * h];
                System.Runtime.InteropServices.Marshal.Copy((IntPtr)p0, copy, 0, copy.Length);
                fixed (byte* c0 = copy)
                {
                    for (int y = 1; y < h - 1; y++)
                    {
                        byte* up = c0 + (y - 1) * stride, mid = c0 + y * stride, dn = c0 + (y + 1) * stride;
                        byte* o = p0 + y * stride;
                        for (int x = 1; x < w - 1; x++)
                        {
                            for (int ch = 0; ch < 3; ch++)
                            {
                                int i = x * 3 + ch;
                                // Gaussian-ish 3x3 blur [1 2 1; 2 4 2; 1 2 1] / 16
                                int blur = up[i - 3] + 2 * up[i] + up[i + 3] + 2 * mid[i - 3] + 4 * mid[i] + 2 * mid[i + 3] + dn[i - 3] + 2 * dn[i] + dn[i + 3];
                                double v = mid[i] + amount * (mid[i] - blur / 16.0);
                                o[i] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v + 0.5);
                            }
                        }
                    }
                }
            }
        }
        finally { bmp.UnlockBits(data); }
    }

    private static byte Clamp(double v) { v = v * 255 + 0.5; return (byte)(v < 0 ? 0 : v > 255 ? 255 : v); }

    public byte[]? EncodeJpeg(IRenderedFrame img, int quality)
    {
        if (img is not RenderedFrame rf || _jpegCodec == null) return null;
        try
        {
            using var ms = new MemoryStream(16 * 1024);
            using var ps = new EncoderParameters(1);
            ps.Param[0] = new EncoderParameter(Encoder.Quality, (long)Math.Clamp(quality, 10, 95));
            lock (rf.Sync) rf.Bitmap.Save(ms, _jpegCodec, ps);   // GDI+ writes baseline JFIF
            return Jpeg.StripMetadata(ms.ToArray());
        }
        catch { return null; }
    }

    public byte[]? Png(ICapturedFrame frame)
    {
        if (frame is not CapturedFrame src) return null;
        lock (src.Sync)
        {
            if (src.Disposed) return null;
            try
            {
                // 24bpp copy so the PNG has no (garbage) alpha channel.
                using var copy = src.Bitmap.Clone(new Rectangle(0, 0, src.Width, src.Height), PixelFormat.Format24bppRgb);
                using var ms = new MemoryStream();
                copy.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
            catch { return null; }
        }
    }
}

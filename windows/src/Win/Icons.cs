using System.Drawing;
using System.Drawing.Drawing2D;

namespace CardputerRemote.Win;

/// Tray / window icons drawn in code (a small keyboard glyph; green screen dot when connected).
internal static class Icons
{
    private static Icon? _idle, _connected, _app;

    public static Icon Idle => _idle ??= Make(32, false);
    public static Icon Connected => _connected ??= Make(32, true);
    public static Icon App => _app ??= Make(64, false);

    private static Icon Make(int size, bool connected)
    {
        using var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            float s = size / 32f;
            // Device body
            var body = new RectangleF(2 * s, 6 * s, 28 * s, 21 * s);
            using (var path = Rounded(body, 4 * s))
            using (var fill = new SolidBrush(connected ? Color.FromArgb(255, 32, 140, 80) : Color.FromArgb(255, 70, 76, 88)))
            using (var pen = new Pen(Color.FromArgb(255, 20, 20, 24), Math.Max(1, 1.2f * s)))
            {
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
            }
            // Keys: 3 rows
            using var key = new SolidBrush(Color.FromArgb(240, 245, 245, 245));
            float kw = 3.4f * s, kh = 3.2f * s, gap = 1.2f * s;
            for (int row = 0; row < 3; row++)
            {
                int n = row == 2 ? 4 : 6;
                float rowW = n * kw + (n - 1) * gap;
                float x0 = 16 * s - rowW / 2, y = (10 + row * 4.6f) * s;
                if (row == 2)
                {
                    // space bar row
                    g.FillRectangle(key, x0, y, kw, kh);
                    g.FillRectangle(key, x0 + kw + gap, y, rowW - 2 * (kw + gap), kh);
                    g.FillRectangle(key, x0 + rowW - kw, y, kw, kh);
                    continue;
                }
                for (int i = 0; i < n; i++) g.FillRectangle(key, x0 + i * (kw + gap), y, kw, kh);
            }
            if (connected)
            {
                using var dot = new SolidBrush(Color.FromArgb(255, 120, 255, 140));
                using var ring = new Pen(Color.FromArgb(255, 10, 60, 20), Math.Max(1, s));
                g.FillEllipse(dot, 22 * s, 1 * s, 9 * s, 9 * s);
                g.DrawEllipse(ring, 22 * s, 1 * s, 9 * s, 9 * s);
            }
        }
        IntPtr h = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(h).Clone(); }   // the clone owns its own handle
        finally { Native.DestroyIcon(h); }
    }

    private static GraphicsPath Rounded(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

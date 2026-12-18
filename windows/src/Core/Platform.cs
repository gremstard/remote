// Contracts between the cross-platform core (protocol, engine, Claude bridge) and the
// OS-specific layer (screen capture, rendering, input, system actions).
// Coordinates: "global" = virtual-desktop pixels (Windows) / points (macOS), top-left origin.
namespace CardputerRemote;

public readonly record struct PointD(double X, double Y);

public readonly record struct RectD(double X, double Y, double W, double H)
{
    public double MinX => X; public double MinY => Y; public double MaxX => X + W; public double MaxY => Y + H;
    public double MidX => X + W / 2; public double MidY => Y + H / 2;
    public bool Contains(PointD p) => p.X >= X && p.X < MaxX && p.Y >= Y && p.Y < MaxY;
    public bool Intersects(RectD o) => X < o.MaxX && o.X < MaxX && Y < o.MaxY && o.Y < MaxY;
    public RectD Intersect(RectD o)
    {
        double x1 = Math.Max(X, o.X), y1 = Math.Max(Y, o.Y), x2 = Math.Min(MaxX, o.MaxX), y2 = Math.Min(MaxY, o.MaxY);
        return x2 <= x1 || y2 <= y1 ? new RectD(0, 0, 0, 0) : new RectD(x1, y1, x2 - x1, y2 - y1);
    }
}

/// One monitor. Bounds are in global coordinates; PixelWidth/Height are the captured frame size.
public sealed class DisplayInfo
{
    public required string Name { get; init; }
    public required RectD Bounds { get; init; }
    public required int PixelWidth { get; init; }
    public required int PixelHeight { get; init; }
    public double ScaleX => PixelWidth / Bounds.W;
    public double ScaleY => PixelHeight / Bounds.H;
    public PointD ToPixels(PointD g) => new((g.X - Bounds.X) * ScaleX, (g.Y - Bounds.Y) * ScaleY);
    public RectD ToPixels(RectD r) { var a = ToPixels(new PointD(r.X, r.Y)); return new RectD(a.X, a.Y, r.W * ScaleX, r.H * ScaleY); }
}

public enum ColorMode { Normal, Grayscale, HighContrast, Invert, InvertGray, Warm }
public enum AspectMode { Fit, Fill, Stretch }

public sealed class RenderRequest
{
    public RectD Region;            // captured-frame pixels, top-left origin
    public AspectMode Aspect;
    public ColorMode Color;
    public int Sharpen;             // 0 off, 1 normal, 2 high
    public PointD? Cursor;          // captured-frame pixels
    public double CursorSize = 13;  // output pixels
    public RectD? Caret;            // captured-frame pixels
    public bool Dragging;
}

/// Opaque captured frame (owned by the capturer; valid until the next LatestFrame()).
public interface ICapturedFrame { int Width { get; } int Height { get; } }

/// Opaque 240x135 rendered image.
public interface IRenderedFrame { }

public interface IScreenCapturer
{
    /// Display currently being captured (null when stopped).
    DisplayInfo? Display { get; }
    /// Number of monitors attached.
    int DisplayCount { get; }
    /// Starts (or restarts) capture of monitor `index` (0-based, already wrapped by the caller).
    Task StartAsync(int index, int fps);
    Task StopAsync();
    /// Most recent frame or null. Must be cheap; called from the engine thread at up to ~30 Hz.
    ICapturedFrame? LatestFrame();
    event Action<string>? Error;
}

public interface IFrameRenderer
{
    /// Crop/scale/filter `frame` into a 240x135 image (see RenderRequest). Null on failure.
    IRenderedFrame? Render(ICapturedFrame frame, RenderRequest req);
    /// Baseline JPEG, no APPn/COM segments (use Jpeg.StripMetadata). quality 10..95.
    byte[]? EncodeJpeg(IRenderedFrame img, int quality);
    /// Full-resolution PNG of a captured frame (screenshot command).
    byte[]? Png(ICapturedFrame frame);
}

/// Modifier bitmask on the wire (Cardputer keys: Aa/shift, ctrl, opt, alt(=cmd), fn).
[Flags] public enum Mods { None = 0, Shift = 1, Ctrl = 2, Opt = 4, Cmd = 8, Fn = 16 }

public interface IInputInjector
{
    bool UnicodeTyping { get; set; }
    /// False when the OS blocks synthetic input (macOS Accessibility). Windows: true.
    bool HasPermission { get; }
    PointD CursorLocation { get; }           // global coordinates
    bool IsDragging { get; }
    void KeyTap(int hidUsage, Mods mods);    // USB-HID usage code
    void SetHeldModifiers(Mods mods);        // sticky modifiers held down
    void MoveMouse(double dx, double dy);
    void MouseButton(int button, bool down); // 0 left, 1 right, 2 middle
    void Click(int button, int count);
    void Scroll(double dx, double dy);
    void GlobeTap();                         // macOS fn/Globe; Windows: Win key
    void TypeText(string text);
    void ReleaseAll();
}

/// Front window / text caret, for window-focus and follow modes. Global coordinates.
public interface IFocusTracker
{
    RectD? FrontWindowBounds();
    RectD? CaretBounds();
    string FrontAppName();
}

/// Console ("X <line>") and quick actions ("A <name>") - OS specific.
public interface ICommandRunner
{
    /// Runs a console line; reply may be called from any thread, once.
    void Run(string line, Action<List<string>> reply);
    /// Quick action by name; returns the OSD text, or null if unknown.
    string? Action(string name);
    Func<bool> AllowShell { get; set; }
    /// View commands handled by the engine ("zoom 4"); returns reply or null.
    Func<string, string?>? EngineCommand { get; set; }
}

/// Everything OS-specific the engine needs.
public sealed class PlatformServices
{
    public required IScreenCapturer Capturer { get; init; }
    public required IFrameRenderer Renderer { get; init; }
    public required IInputInjector Injector { get; init; }
    public required IFocusTracker Focus { get; init; }
    public required ICommandRunner Commands { get; init; }
    /// Where screenshots go (Desktop).
    public required string ScreenshotDir { get; init; }
    /// Computer name shown on the Cardputer (ASCII, <= 40 chars).
    public required string HostName { get; init; }
}

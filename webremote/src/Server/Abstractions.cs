namespace WebRemote.Server;

/// <summary>One physical monitor. Coordinates are physical pixels on the virtual desktop.</summary>
public sealed record MonitorInfo(int Index, string Name, int X, int Y, int Width, int Height, bool Primary);

/// <summary>An encoded frame. Width/Height = size of the JPEG; SourceWidth/SourceHeight = monitor size.</summary>
public sealed record CapturedFrame(byte[] Jpeg, int Width, int Height, int SourceWidth, int SourceHeight);

public interface IScreenSource
{
    IReadOnlyList<MonitorInfo> GetMonitors();

    /// <summary>Capture a monitor (with the mouse cursor drawn in) and encode it as JPEG.
    /// maxWidth &lt;= 0 means native size. quality is 1..100. Returns null if capture failed
    /// (e.g. secure desktop / UAC prompt).</summary>
    CapturedFrame? Capture(int monitorIndex, int maxWidth, int quality);
}

[Flags]
public enum KeyModifiers { None = 0, Ctrl = 1, Shift = 2, Alt = 4, Meta = 8 }

public enum MouseButton { Left = 0, Middle = 1, Right = 2, Back = 3, Forward = 4 }

public interface IInputSink
{
    /// <summary>Key down/up. code = browser KeyboardEvent.code (physical key, e.g. "KeyA", "ArrowLeft").
    /// mods = modifier state the browser reported with the event (after Mac->Ctrl mapping).</summary>
    void Key(string code, bool down, KeyModifiers mods);
    void MouseMoveRelative(int dx, int dy);
    /// <summary>x,y normalized 0..1 within the given monitor.</summary>
    void MouseMoveAbsolute(int monitorIndex, double x, double y);
    void MouseButton(MouseButton button, bool down);
    /// <summary>Wheel in Windows units (120 = one notch). dy &gt; 0 scrolls up/away, dx &gt; 0 scrolls right.</summary>
    void Wheel(int dx, int dy);
    /// <summary>Type literal text (Unicode), independent of keyboard layout.</summary>
    void Text(string text);
    /// <summary>Release every key and mouse button this sink has pressed.</summary>
    void ReleaseAll();
}

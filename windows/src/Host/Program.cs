// Headless test host: the real Engine + ClaudeBridge with fake screen/input, logging to stdout.
// Env: CPR_DATA_DIR (default: a temp dir), CPR_SEED_DEVICE="<id>:<keyhex>:<name>",
//      CPR_FAKE_DISPLAYS (default 1), CPR_NOCAPTURE / CPR_TESTCODE (engine test hooks).
using System.Text;
using CardputerRemote;
using CardputerRemote.Claude;

static void Out(string s) { lock (typeof(Console)) Console.WriteLine(s); }

var dataDir = Environment.GetEnvironmentVariable("CPR_DATA_DIR");
if (string.IsNullOrEmpty(dataDir)) dataDir = Path.Combine(Path.GetTempPath(), "cpr-host-" + Environment.ProcessId);
Directory.CreateDirectory(dataDir);

if (Environment.GetEnvironmentVariable("CPR_SEED_DEVICE") is { Length: > 0 } seed)
{
    var p = seed.Split(':', 3);
    if (p.Length < 2 || Hex.Decode(p[1]) is not { Length: 32 }) { Out("CPR_SEED_DEVICE must be <id>:<64 hex>:<name>"); return 2; }
    new DeviceStore(dataDir).Upsert(new PairedDevice(p[0], p.Length > 2 ? p[2] : p[0], p[1].ToLowerInvariant(), ""));
    Out($"[host] seeded paired device {p[0]}");
}

int displays = int.TryParse(Environment.GetEnvironmentVariable("CPR_FAKE_DISPLAYS"), out var nd) ? Math.Max(1, nd) : 1;
var platform = new PlatformServices
{
    Capturer = new FakeCapturer(displays),
    Renderer = new FakeRenderer(),
    Injector = new FakeInjector(Out),
    Focus = new FakeFocus(),
    Commands = new EchoCommands(),
    ScreenshotDir = Path.Combine(dataDir, "shots"),
    HostName = "TestHost",
};

var engine = new Engine(platform, q => new ClaudeBridge(q), dataDir);
engine.Log += Out;
engine.Start();
Out($"[host] data dir {dataDir}");

var quit = new ManualResetEventSlim();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.Set(); };
// SIGTERM (kill): cancel the default exit so the loop below can call engine.Stop() (sends BYE).
using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; quit.Set(); });

// Snapshot summary every 2 s (exercises Snapshot() and shows UI-visible state in the log).
string last = "";
while (!quit.Wait(2000))
{
    var s = engine.Snapshot();
    var line = $"[snap] conn={s.ConnectedName ?? "-"}@{s.ConnectedIP} claudeOnly={s.ClaudeOnly} stats='{s.Stats}' display='{s.DisplayName}' " +
               $"nearby=[{string.Join(",", s.Nearby.Select(d => d.Name + (d.ShowingCode ? "*" : "")))}] paired=[{string.Join(",", s.Paired.Select(d => d.Name + (d.Online ? "+" : "")))}] " +
               $"waiting=[{string.Join(",", s.WaitingCodes)}] pair='{s.PairStatus}' preview={(s.Preview != null)} err={s.ListenError ?? "-"} ips=[{string.Join(",", s.LocalIPs)}]";
    if (line != last) { Out(line); last = line; }
}
engine.Stop();
Out("[host] stopped");
return 0;

// ---------------------------------------------------------------- fakes

sealed class FakeFrame(int w, int h, long n) : ICapturedFrame { public int Width => w; public int Height => h; public long N => n; }
sealed class FakeImage(long n, RenderRequest r) : IRenderedFrame { public long N => n; public RenderRequest Req => r; }

/// "Captures" a synthetic frame that changes 10 times a second.
sealed class FakeCapturer(int count) : IScreenCapturer
{
    private volatile DisplayInfo? _display;
    private static readonly long T0 = Environment.TickCount64;
    public DisplayInfo? Display => _display;
    public int DisplayCount => count;
    public event Action<string>? Error;
    public Task StartAsync(int index, int fps)
    {
        _display = index == 0
            ? new DisplayInfo { Name = "Fake 1920x1080", Bounds = new RectD(0, 0, 1920, 1080), PixelWidth = 1920, PixelHeight = 1080 }
            : new DisplayInfo { Name = $"Fake {index + 1}", Bounds = new RectD(1920 * index, 0, 1280, 720), PixelWidth = 1280, PixelHeight = 720 };
        Console.WriteLine($"[capture] start #{index} @ {fps} fps");
        return Task.CompletedTask;
    }
    public Task StopAsync() { if (_display != null) Console.WriteLine("[capture] stop"); _display = null; return Task.CompletedTask; }
    public ICapturedFrame? LatestFrame() => _display is { } d ? new FakeFrame(d.PixelWidth, d.PixelHeight, (Environment.TickCount64 - T0) / 100) : null;
    void Unused() => Error?.Invoke("");
}

/// A fake "JPEG": SOI, an APP1 junk segment (stripped), a DQT-like segment, SOS + payload, EOI.
/// The payload encodes frame number + quality + region so it changes per frame and spans several chunks.
sealed class FakeRenderer : IFrameRenderer
{
    public IRenderedFrame? Render(ICapturedFrame frame, RenderRequest req) => new FakeImage(((FakeFrame)frame).N, req);
    public byte[]? EncodeJpeg(IRenderedFrame img, int quality)
    {
        var f = (FakeImage)img;
        var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]);
        var app1 = Encoding.ASCII.GetBytes("Exif\0\0junk-metadata");
        ms.Write([0xFF, 0xE1, 0, (byte)(app1.Length + 2)]); ms.Write(app1);
        ms.Write([0xFF, 0xDB, 0, 4, 0x11, 0x22]);
        ms.Write([0xFF, 0xDA]);
        var info = Encoding.ASCII.GetBytes($"FRAME n={f.N} q={quality} r={f.Req.Region.X:0},{f.Req.Region.Y:0},{f.Req.Region.W:0},{f.Req.Region.H:0} c={f.Req.Color} ");
        int size = 2500 + quality * 20;   // ~2-3 chunks
        for (int i = 0; i < size; i++) ms.WriteByte(i < info.Length ? info[i] : (byte)('a' + (i + f.N) % 26));
        ms.Write([0xFF, 0xD9]);
        return Jpeg.StripMetadata(ms.ToArray());
    }
    public byte[]? Png(ICapturedFrame frame) => Encoding.ASCII.GetBytes("\x89PNG fake");
}

sealed class FakeInjector(Action<string> log) : IInputInjector
{
    private double _x = 960, _y = 540;
    public bool UnicodeTyping { get; set; }
    public bool HasPermission => true;
    public PointD CursorLocation => new(_x, _y);
    public bool IsDragging => false;
    public void KeyTap(int hidUsage, Mods mods) => log($"[input] KeyTap {hidUsage} {mods}");
    public void SetHeldModifiers(Mods mods) => log($"[input] Mods {mods}");
    public void MoveMouse(double dx, double dy) { _x += dx; _y += dy; log($"[input] Move {dx},{dy}"); }
    public void MouseButton(int button, bool down) => log($"[input] Button {button} {(down ? "down" : "up")}");
    public void Click(int button, int count) => log($"[input] Click {button} x{count}");
    public void Scroll(double dx, double dy) => log($"[input] Scroll {dx},{dy}");
    public void GlobeTap() => log("[input] Globe");
    public void TypeText(string text) => log($"[input] Type '{text}'");
    public void ReleaseAll() => log("[input] ReleaseAll");
}

sealed class FakeFocus : IFocusTracker
{
    public RectD? FrontWindowBounds() => new RectD(100, 100, 800, 600);
    public RectD? CaretBounds() => new RectD(400, 300, 2, 16);
    public string FrontAppName() => "Fake App";
}

/// Console: engine view commands first, "lines N" prints N lines (tests batching), else echoes.
sealed class EchoCommands : ICommandRunner
{
    public Func<bool> AllowShell { get; set; } = () => false;
    public Func<string, string?>? EngineCommand { get; set; }
    public void Run(string line, Action<List<string>> reply)
    {
        if (EngineCommand?.Invoke(line) is { } r) { reply([r]); return; }
        var p = line.Split(' ');
        if (p.Length == 2 && p[0] == "lines" && int.TryParse(p[1], out var n))
        {
            Task.Run(() => reply(Enumerable.Range(1, n).Select(i => $"line {i}\tof {n} - padding padding padding padding").ToList()));
            return;
        }
        reply([$"echo: {line}", $"shell allowed: {AllowShell()}"]);
    }
    public string? Action(string name) => name is "lock" or "mute" or "sleep" ? $"ACTION {name.ToUpperInvariant()}" : null;
}

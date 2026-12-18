using System.Diagnostics;
using System.Reflection;
using WebRemote.Server;

// Dev/test host: runs the real server with a fake screen (animated test pattern) and an input sink that logs.
// env: WR_PORT (default 8090), WR_CODE (default random, printed).
int port = int.TryParse(Environment.GetEnvironmentVariable("WR_PORT"), out var p) ? p : 8090;
string code = Environment.GetEnvironmentVariable("WR_CODE") is { Length: > 0 } c ? c : AuthManager.NewCode();

var server = new RemoteServer(new FakeScreen(), new LoggingInput(),
    new RemoteServerOptions { Port = port, AccessCode = code }, m => Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] LOG {m}"));
await server.StartAsync();
Console.WriteLine($"DevHost: http://localhost:{port}  code={code}");
var done = new TaskCompletionSource();
using var sigInt = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGINT, c => { c.Cancel = true; done.TrySetResult(); });
using var sigTerm = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; done.TrySetResult(); });
await done.Task;
await server.StopAsync();
Console.WriteLine("DevHost stopped");

sealed class FakeScreen : IScreenSource
{
    readonly byte[][] _a, _b;
    readonly Stopwatch _sw = Stopwatch.StartNew();
    public FakeScreen()
    {
        var asm = Assembly.GetExecutingAssembly();
        byte[] Load(string n) { using var s = asm.GetManifestResourceStream(n)!; using var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray(); }
        var names = asm.GetManifestResourceNames().Where(n => n.StartsWith("frames/")).OrderBy(n => n).ToList();
        _a = names.Where(n => n.StartsWith("frames/a")).Select(Load).ToArray();
        _b = names.Where(n => n.StartsWith("frames/b")).Select(Load).ToArray();
    }
    public IReadOnlyList<MonitorInfo> GetMonitors() => new[]
    {
        new MonitorInfo(0, "FAKE1", 0, 0, 1280, 720, true),
        new MonitorInfo(1, "FAKE2", 1280, 0, 1280, 720, false),
    };
    // The pattern animates at 10 fps, so at higher fps caps identical frames occur and get skipped by hash.
    public CapturedFrame? Capture(int monitorIndex, int maxWidth, int quality)
    {
        var set = monitorIndex == 1 ? _b : _a;
        var i = (int)(_sw.ElapsedMilliseconds / 100) % set.Length;
        Thread.Sleep(5); // pretend capture/encode cost
        return new CapturedFrame(set[i], 1280, 720, 1280, 720);
    }
}

sealed class LoggingInput : IInputSink
{
    static void W(string s) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] INPUT {s}");
    public void Key(string code, bool down, KeyModifiers mods) => W($"key {(down ? "down" : "up")} {code} mods={mods}");
    public void MouseMoveRelative(int dx, int dy) => W($"move rel {dx} {dy}");
    public void MouseMoveAbsolute(int monitorIndex, double x, double y) => W($"move abs mon={monitorIndex} {x:F3} {y:F3}");
    public void MouseButton(MouseButton button, bool down) => W($"button {button} {(down ? "down" : "up")}");
    public void Wheel(int dx, int dy) => W($"wheel {dx} {dy}");
    public void Text(string text) => W($"text \"{text}\"");
    public void ReleaseAll() => W("release-all");
}

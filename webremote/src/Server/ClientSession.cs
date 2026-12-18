using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WebRemote.Server;

/// <summary>One controlling WebSocket client: frame pump with ack-based flow control + input receiver.</summary>
sealed class ClientSession
{
    const int MaxMessageBytes = 1024 * 1024;
    const int AckTimeoutMs = 3000;

    readonly RemoteServer _server;
    readonly WebSocket _ws;
    readonly IScreenSource _screen;
    readonly IInputSink _input;
    readonly SemaphoreSlim _sendLock = new(1, 1);
    readonly SemaphoreSlim _ackSignal = new(0, 1);
    readonly SemaphoreSlim _wake = new(0, 1);
    readonly CancellationTokenSource _cts = new();
    public string RemoteIp { get; }

    // Stream settings (changed by the client)
    volatile int _fps = 30, _quality = 70, _maxWidth = 1920, _monitor = -1;
    volatile bool _forceFrame = true;
    int _framesSent, _bytesSent, _skipped; double _capMsSum;

    public ClientSession(RemoteServer server, WebSocket ws, string ip, IScreenSource screen, IInputSink input)
    { _server = server; _ws = ws; RemoteIp = ip; _screen = screen; _input = input; }

    public async Task RunAsync(CancellationToken requestAborted)
    {
        using var link = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, _cts.Token);
        var ct = link.Token;
        var mons = _server.Monitors();
        _monitor = mons.FirstOrDefault(m => m.Primary)?.Index ?? mons.FirstOrDefault()?.Index ?? 0;
        await SendHelloAsync(ct);

        var pump = Task.Run(() => FramePumpAsync(ct), ct);
        var stats = Task.Run(() => StatsLoopAsync(ct), ct);
        try { await ReceiveLoopAsync(ct); }
        finally
        {
            _cts.Cancel();
            try { await Task.WhenAll(pump, stats); } catch { }
        }
    }

    public async Task KickAsync(string reason)
    {
        try
        {
            await SendTextAsync(JsonSerializer.Serialize(new { t = reason }), CancellationToken.None, 1000);
            using var cts = new CancellationTokenSource(1500);
            await _ws.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, reason, cts.Token);
        }
        catch { }
        finally { _cts.Cancel(); }
    }

    Task SendHelloAsync(CancellationToken ct)
    {
        var mons = _server.Monitors();
        return SendTextAsync(JsonSerializer.Serialize(new
        {
            t = "hello",
            monitors = mons.Select(m => new { index = m.Index, name = m.Name, x = m.X, y = m.Y, width = m.Width, height = m.Height, primary = m.Primary }),
            monitor = _monitor, fps = _fps, quality = _quality, maxWidth = _maxWidth,
        }), ct);
    }

    async Task SendTextAsync(string json, CancellationToken ct, int timeoutMs = 5000)
    {
        if (!await _sendLock.WaitAsync(timeoutMs, ct)) return;
        try
        {
            if (_ws.State != WebSocketState.Open) return;
            await _ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct);
        }
        finally { _sendLock.Release(); }
    }

    async Task FramePumpAsync(CancellationToken ct)
    {
        byte[]? lastHash = null;
        var sw = Stopwatch.StartNew();
        long nextDue = 0;
        bool awaitingAck = false;
        while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
        {
            if (awaitingAck)
            {
                bool acked;
                try { acked = await _ackSignal.WaitAsync(AckTimeoutMs, ct); } catch (OperationCanceledException) { break; }
                awaitingAck = false;
                if (!acked) _forceFrame = true; // ack lost / client stalled: resend a full frame
            }

            long now = sw.ElapsedMilliseconds;
            if (nextDue > now)
            {
                try { await _wake.WaitAsync((int)(nextDue - now), ct); } catch (OperationCanceledException) { break; }
            }
            nextDue = sw.ElapsedMilliseconds + 1000 / Math.Clamp(_fps, 1, 60);

            int mon = _monitor, q = _quality, mw = _maxWidth;
            var t0 = sw.Elapsed.TotalMilliseconds;
            CapturedFrame? frame;
            try { frame = await Task.Run(() => _screen.Capture(mon, mw, q), ct); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _server.Log("Capture failed: " + ex.Message); frame = null; }
            var capMs = sw.Elapsed.TotalMilliseconds - t0;
            if (frame == null) { nextDue = sw.ElapsedMilliseconds + 250; continue; }

            var hash = MD5.HashData(frame.Jpeg); // only for change detection
            bool force = _forceFrame;
            if (!force && lastHash != null && hash.AsSpan().SequenceEqual(lastHash))
            { Interlocked.Increment(ref _skipped); continue; }
            _forceFrame = false;
            lastHash = hash;

            if (!await _sendLock.WaitAsync(5000, ct)) continue;
            try
            {
                if (_ws.State != WebSocketState.Open) break;
                // drain a stale ack (if any) so the next wait really waits for this frame
                _ackSignal.Wait(0);
                await _ws.SendAsync(frame.Jpeg, WebSocketMessageType.Binary, true, ct);
            }
            catch (Exception) { break; }
            finally { _sendLock.Release(); }
            awaitingAck = true;
            Interlocked.Increment(ref _framesSent);
            Interlocked.Add(ref _bytesSent, frame.Jpeg.Length);
            lock (this) _capMsSum += capMs;
        }
    }

    async Task StatsLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(1000, ct); } catch { break; }
            int f = Interlocked.Exchange(ref _framesSent, 0);
            int b = Interlocked.Exchange(ref _bytesSent, 0);
            int sk = Interlocked.Exchange(ref _skipped, 0);
            double cap; lock (this) { cap = _capMsSum; _capMsSum = 0; }
            try
            {
                await SendTextAsync(JsonSerializer.Serialize(new
                {
                    t = "stats", fps = f, kbps = b * 8 / 1000, skipped = sk,
                    capMs = f > 0 ? Math.Round(cap / f, 1) : 0,
                }), ct);
            }
            catch { break; }
        }
    }

    async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (_ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult r;
            do
            {
                r = await _ws.ReceiveAsync(buf, ct);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    try { await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch { }
                    return;
                }
                ms.Write(buf, 0, r.Count);
                if (ms.Length > MaxMessageBytes) { await _ws.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "too big", ct); return; }
            } while (!r.EndOfMessage);
            if (r.MessageType != WebSocketMessageType.Text) continue;
            try { Handle(ms.GetBuffer().AsSpan(0, (int)ms.Length)); }
            catch (Exception ex) { _server.Log("Bad message: " + ex.Message); }
        }
    }

    void Handle(ReadOnlySpan<byte> json)
    {
        using var doc = JsonDocument.Parse(json.ToArray());
        var e = doc.RootElement;
        string t = e.GetProperty("t").GetString() ?? "";
        switch (t)
        {
            case "ack":
                if (_ackSignal.CurrentCount == 0) { try { _ackSignal.Release(); } catch (SemaphoreFullException) { } }
                break;
            case "ping":
                _ = SendTextAsync(JsonSerializer.Serialize(new { t = "pong", ts = e.GetProperty("ts").GetDouble() }), _cts.Token);
                break;
            case "key":
                {
                    var code = e.GetProperty("code").GetString() ?? "";
                    if (code.Length == 0 || code.Length > 40) return;
                    var mods = KeyModifiers.None;
                    if (Bool(e, "ctrl")) mods |= KeyModifiers.Ctrl;
                    if (Bool(e, "shift")) mods |= KeyModifiers.Shift;
                    if (Bool(e, "alt")) mods |= KeyModifiers.Alt;
                    if (Bool(e, "meta")) mods |= KeyModifiers.Meta;
                    _input.Key(code, Bool(e, "down"), mods);
                    break;
                }
            case "mm":
                {
                    int dx = Math.Clamp(e.GetProperty("dx").GetInt32(), -5000, 5000);
                    int dy = Math.Clamp(e.GetProperty("dy").GetInt32(), -5000, 5000);
                    if (dx != 0 || dy != 0) _input.MouseMoveRelative(dx, dy);
                    break;
                }
            case "ma":
                {
                    double x = Math.Clamp(e.GetProperty("x").GetDouble(), 0, 1);
                    double y = Math.Clamp(e.GetProperty("y").GetDouble(), 0, 1);
                    _input.MouseMoveAbsolute(_monitor, x, y);
                    break;
                }
            case "mb":
                {
                    int b = e.GetProperty("b").GetInt32();
                    if (b < 0 || b > 4) return;
                    _input.MouseButton((MouseButton)b, Bool(e, "down"));
                    break;
                }
            case "wh":
                {
                    int dx = Math.Clamp(e.TryGetProperty("dx", out var x) ? x.GetInt32() : 0, -12000, 12000);
                    int dy = Math.Clamp(e.TryGetProperty("dy", out var y) ? y.GetInt32() : 0, -12000, 12000);
                    if (dx != 0 || dy != 0) _input.Wheel(dx, dy);
                    break;
                }
            case "text":
                {
                    var s = e.GetProperty("s").GetString();
                    if (!string.IsNullOrEmpty(s)) _input.Text(s.Length > 100_000 ? s[..100_000] : s);
                    break;
                }
            case "release":
                _input.ReleaseAll();
                break;
            case "set":
                {
                    if (e.TryGetProperty("fps", out var f)) _fps = Math.Clamp(f.GetInt32(), 1, 60);
                    if (e.TryGetProperty("quality", out var q)) _quality = Math.Clamp(q.GetInt32(), 10, 95);
                    if (e.TryGetProperty("maxWidth", out var w)) { int v = w.GetInt32(); _maxWidth = v <= 0 ? 0 : Math.Clamp(v, 320, 7680); }
                    if (e.TryGetProperty("monitor", out var m))
                    {
                        int idx = m.GetInt32();
                        if (_server.Monitors().Any(mm => mm.Index == idx) && idx != _monitor)
                        {
                            _input.ReleaseAll();
                            _monitor = idx;
                            _ = SendHelloAsync(_cts.Token);
                        }
                    }
                    _forceFrame = true;
                    _server.Log($"Settings: fps={_fps} quality={_quality} maxWidth={_maxWidth} monitor={_monitor}");
                    if (_wake.CurrentCount == 0) { try { _wake.Release(); } catch (SemaphoreFullException) { } }
                    break;
                }
        }
    }

    static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}

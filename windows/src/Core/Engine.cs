// Networking / streaming engine: port of mac/Sources/CardputerRemote/Engine.swift.
// Everything (state, sockets, sessions, Claude bridge calls) runs on `Queue`.
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;

namespace CardputerRemote;

public enum FollowMode { Off, Mouse, Caret }

/// Live state of one connected Cardputer.
internal sealed class Session
{
    public readonly string DeviceID, Name, Nonce;
    public readonly byte[] Key;
    public Peer Peer;
    public ulong LastSeq;
    public DateTime LastHeard = DateTime.UtcNow;
    public readonly DateTime Started = DateTime.UtcNow;

    // View
    public double Zoom = 1;
    public PointD? Focus;                   // centre of view, captured-frame pixels
    public FollowMode Follow = FollowMode.Off;
    public int Sharpen = 1;
    public ColorMode Color = ColorMode.Normal;
    public AspectMode Aspect = AspectMode.Fit;
    public bool WindowFocus;
    public int CursorMode = 1;              // 0 hidden, 1 auto-hide, 2 always
    public bool RemoteMode;
    public int FpsCap = 20;
    public bool VideoOn = true;
    public int DisplayIndex;
    public bool ClaudeOnly;                 // Claude mode: no screen capture, no input
    public readonly Dictionary<int, string> CcCache = new();   // replies to recent Claude requests (retransmit-safe)

    // Streaming
    public uint FrameID;
    public (uint Id, double Sent)? Inflight;
    public byte[]? LastSentData;
    public double LastSendTime;
    public int Quality = 70;
    public bool ForceFrame = true;

    // Stats (rolling)
    public int SentFrames, AckedFrames, LostFrames, BytesSent;
    public double RttSum, LastAdapt, Fps, Kbps, RttMs, LastStatTime;
    public int StatFrames, StatBytes;

    // Tracking
    public PointD LastCursor;
    public double LastCursorMove;
    public RectD? CaretGlobal, WindowGlobal;

    public Session(string deviceID, string name, byte[] key, Peer peer, string nonce)
    { DeviceID = deviceID; Name = name; Key = key; Peer = peer; Nonce = nonce; }
}

internal sealed class NearbyDevice
{
    public required string Id;
    public required string Name;
    public required Peer Peer;
    public bool Paired;
    public DateTime LastSeen;
    public string? PairNonce;               // set while the Cardputer shows a pairing code
    public DateTime PairSeen = DateTime.MinValue;
}

public sealed class Engine
{
    static readonly double[] ZoomSteps = { 1, 1.25, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10, 12, 16, 20, 24 };
    static readonly string[] ColorLabels = { "NORMAL", "GRAYSCALE", "HI-CONTRAST", "INVERT", "DARK READER", "NIGHT (WARM)" };
    static readonly string[] AspectLabels = { "FIT (letterbox)", "FILL (crop)", "STRETCH" };
    static readonly string[] FollowLabels = { "FOLLOW: OFF", "FOLLOW: MOUSE", "FOLLOW: TEXT CARET" };
    static readonly Stopwatch Clock = Stopwatch.StartNew();
    static double Uptime => Clock.Elapsed.TotalSeconds;

    public PlatformServices Platform { get; }
    public IClaudeBridge Claude { get; }
    public string DataDir { get; }
    public SerialQueue Queue { get; }
    public EngineSettings Settings { get; private set; } = new();
    /// Raised (throttled, on a thread-pool thread) when anything the UI shows may have changed.
    public event Action? Changed;
    /// "HH:mm:ss  text" lines.
    public event Action<string>? Log;

    private readonly DeviceStore _store;
    private readonly string _hostName;
    private UdpEndpoint? _socket;
    private string? _startError;
    private Session? _session;
    private readonly Dictionary<string, NearbyDevice> _nearby = new();
    private readonly Dictionary<string, (string Nonce, Peer Peer, DateTime Time)> _challenges = new();
    /// Pairing attempts sent after the user typed a code (one per Cardputer showing a code).
    private readonly Dictionary<string, (string Name, byte[] Key, string HostNonce, DateTime Time)> _pairAttempts = new();
    private DateTime? _pairStarted;
    private int _pairBad;
    private (string Text, bool? Ok)? _pairStatus;

    private PreciseTicker? _frameTimer;
    private IDisposable? _housekeepingTimer;
    private bool _caretBusy;
    private double _lastCaretPoll, _lastWindowPoll;
    private bool _restartingCapture;
    private IRenderedFrame? _lastPreview;
    private List<LocalAddress> _localAddrs = new();
    private DateTime _localAddrsAt = DateTime.MinValue;
    private int _changePending;
    private bool _started;

    private static readonly bool NoCapture = Environment.GetEnvironmentVariable("CPR_NOCAPTURE") != null;   // tests
    private static readonly string? TestCode = Environment.GetEnvironmentVariable("CPR_TESTCODE");          // tests

    public Engine(PlatformServices platform, IClaudeBridge claude, string dataDir)
        : this(platform, _ => claude, dataDir, null) { }

    /// For a bridge that needs the engine's queue in its constructor:
    /// `new Engine(platform, q => new ClaudeBridge(q), dataDir)`.
    public Engine(PlatformServices platform, Func<SerialQueue, IClaudeBridge> claudeFactory, string dataDir)
        : this(platform, claudeFactory, dataDir, null) { }

    private Engine(PlatformServices platform, Func<SerialQueue, IClaudeBridge> claudeFactory, string dataDir, object? _)
    {
        Platform = platform;
        DataDir = dataDir;
        Queue = new SerialQueue("engine");
        Claude = claudeFactory(Queue);
        _store = new DeviceStore(dataDir);
        // The Cardputer fonts are ASCII-only.
        var n = Ascii((platform.HostName ?? "").Replace('’', '\''));
        _hostName = string.IsNullOrWhiteSpace(n) ? "Computer" : (n.Length > 40 ? n[..40] : n);
        Claude.OnLog = WriteLog;
        Claude.OnChange = Notify;
        Platform.Commands.AllowShell = () => Settings.AllowShell;
        Platform.Commands.EngineCommand = ConsoleViewCommand;
        Platform.Capturer.Error += msg => Queue.Post(() => { WriteLog("Capture stopped: " + msg); Osd("O", "CAPTURE ERROR"); });
    }

    // ------------------------------------------------------------------ lifecycle

    public void Start()
    {
        Queue.Post(() =>
        {
            if (_started) return;
            _started = true;
            try
            {
                _socket = new UdpEndpoint(Proto.HostPort, Queue, Receive);
                _startError = null;
                WriteLog($"Listening on UDP {Proto.HostPort}");
            }
            catch (Exception e)
            {
                _startError = e.Message;
                WriteLog("ERROR: " + e.Message);
            }
            RefreshLocalAddresses();
            _housekeepingTimer = Queue.Every(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), Housekeeping);
            Claude.RefreshLoginState();
            Notify();
        });
    }

    /// Ends the session (tells the Cardputer), stops timers and capture, closes the socket and
    /// stops every Claude process. Blocks until done.
    public void Stop()
    {
        Queue.Invoke(() =>
        {
            EndSession("host app closed");
            _housekeepingTimer?.Dispose(); _housekeepingTimer = null;
            StopFrameTimer();
            _socket?.Dispose(); _socket = null;
            try { Claude.EndAll(); } catch (Exception e) { WriteLog("Claude shutdown: " + e.Message); }
            _started = false;
        });
        try { Platform.Capturer.StopAsync().Wait(2000); } catch { }
    }

    private void WriteLog(string s) => Log?.Invoke($"{DateTime.Now:HH:mm:ss}  {s}");

    /// Coalesces bursts of changes into one Changed event ~50 ms later, raised off the engine thread.
    private void Notify()
    {
        if (Interlocked.Exchange(ref _changePending, 1) == 1) return;
        Task.Delay(50).ContinueWith(_ =>
        {
            Volatile.Write(ref _changePending, 0);
            try { Changed?.Invoke(); } catch (Exception e) { Console.Error.WriteLine("Changed handler: " + e); }
        });
    }

    // ------------------------------------------------------------------ UI-facing API

    public EngineSnapshot Snapshot() => Queue.Invoke(() =>
    {
        var s = _session;
        string stats = s == null ? "" :
            $"{Round(s.Fps)} fps · Q{s.Quality} · {(int)s.Kbps} kbps · {(int)s.RttMs} ms · zoom {Fmt(s.Zoom)}x · {(s.RemoteMode ? "REMOTE" : "VIEW")}";
        string disp = s != null ? Platform.Capturer.Display?.Name ?? "" : "";
        var pairedIds = _store.Devices.Select(d => d.Id).ToHashSet();
        var nearby = _nearby.Values.Where(d => !pairedIds.Contains(d.Id)).OrderBy(d => d.Name, StringComparer.Ordinal)
            .Select(d => new DeviceRow(d.Id, d.Name, d.Peer.IpString, false, true, d.PairNonce != null)).ToList();
        var paired = _store.Devices.Select(d =>
        {
            _nearby.TryGetValue(d.Id, out var nb);
            return new DeviceRow(d.Id, d.Name, nb?.Peer.IpString ?? d.LastIP, true, nb != null || s?.DeviceID == d.Id, nb?.PairNonce != null);
        }).ToList();
        var waiting = _nearby.Values.Where(d => d.PairNonce != null).Select(d => d.Name).OrderBy(x => x, StringComparer.Ordinal).ToList();
        return new EngineSnapshot(
            s?.Name, s?.Peer.IpString ?? "", s?.ClaudeOnly ?? false, stats, disp,
            nearby, paired, _pairStatus?.Text, _pairStatus?.Ok, waiting,
            s != null && !s.ClaudeOnly ? _lastPreview : null, _startError,
            _localAddrs.Select(a => a.Address.ToString()).Distinct().ToList(),
            Claude.Status, Claude.LiveRows());
    });

    /// The user typed the code shown on a Cardputer. Both sides derive the key from the code plus
    /// two random nonces and prove it to each other; nothing secret goes over the network.
    public void PairWithCode(string raw)
    {
        var code = new string((raw ?? "").Where(char.IsAsciiDigit).ToArray());
        Queue.Post(() =>
        {
            if (code.Length != 6) { _pairStatus = ("Type the 6-digit code shown on the Cardputer.", false); Notify(); return; }
            var now = DateTime.UtcNow;
            var waiting = _nearby.Values.Where(d => d.PairNonce != null && (now - d.PairSeen).TotalSeconds < 4).ToList();
            if (waiting.Count == 0)
            {
                _pairStatus = ("No Cardputer is showing a code. On it, choose \"Pair with a computer\".", false);
                Notify(); return;
            }
            _pairAttempts.Clear();
            foreach (var d in waiting)
            {
                var hostNonce = Crypto.RandomHex(12);
                var key = Crypto.Hmac(Encoding.UTF8.GetBytes(code), "CPRKEY" + d.PairNonce + hostNonce);
                _pairAttempts[d.Id] = (d.Name, key, hostNonce, now);
                var proof = Crypto.HmacHex(key, "PAIRMAC" + d.Id + hostNonce);
                for (int i = 0; i < 2; i++) Send($"PAIRTRY {d.Id} {hostNonce} {proof} {_hostName}", d.Peer);
            }
            _pairStarted = now;
            _pairStatus = ("Pairing...", null);
            Notify();
        });
    }

    public void Forget(string deviceId) => Queue.Post(() =>
    {
        if (_session?.DeviceID == deviceId) EndSession("unpaired on computer");
        _store.Remove(deviceId);
        if (_nearby.TryGetValue(deviceId, out var nb)) nb.Paired = false;
        Notify();
    });

    public void Disconnect() => Queue.Post(() => EndSession("disconnected from computer"));

    public void UpdateSettings(EngineSettings s)
    {
        var copy = s.Clone();
        Queue.Post(() =>
        {
            Settings = copy;
            Platform.Injector.UnicodeTyping = copy.UnicodeTyping;
            if (_session is { } sess) { sess.FpsCap = Math.Min(sess.FpsCap, copy.MaxFPS); sess.Quality = Math.Min(sess.Quality, copy.MaxQuality); }
            Notify();
        });
    }

    /// UI calls this when monitors are added/removed/resized: restart capture of the same index.
    public void DisplaysChanged() => Queue.Post(() => { if (_session is { ClaudeOnly: false } s) StartCapture(s.DisplayIndex); });

    // ------------------------------------------------------------------ sending

    private void Send(string text, Peer peer) => _socket?.Send(Encoding.UTF8.GetBytes(Proto.Magic + " " + text), peer);

    private void Osd(string color, string text)
    {
        if (_session is { } s) Send($"O {color} {Ascii(text)}", s.Peer);
    }

    /// The Cardputer's bitmap fonts are ASCII-only.
    public static string Ascii(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var r in s.EnumerateRunes())
        {
            int v = r.Value;
            switch (v)
            {
                case >= 32 and < 127: sb.Append((char)v); break;
                case 0x2018 or 0x2019 or 0x2032: sb.Append('\''); break;
                case 0x201C or 0x201D: sb.Append('"'); break;
                case 0x2013 or 0x2014 or 0x2212: sb.Append('-'); break;
                case 0x2026: sb.Append("..."); break;
                case 0x00A0 or 0x202F or 0x2009 or 0x2007: sb.Append(' '); break;
                case 0x00B0: sb.Append("deg"); break;
                case 0x2022 or 0x00B7: sb.Append('*'); break;
                case 0x2192: sb.Append("->"); break;
                case >= 0xC0 and <= 0xFF:
                    var d = r.ToString().Normalize(NormalizationForm.FormD)[0];   // é -> e
                    sb.Append(d < 128 ? d : '?'); break;
                default: sb.Append(Rune.IsWhiteSpace(r) ? ' ' : '?'); break;
            }
        }
        return sb.ToString();
    }

    /// Console output: "R <lines>" packets of <= ~1100 bytes, then "RE" (end of reply).
    private void SendLines(List<string> lines)
    {
        if (_session is not { } s) return;
        var batch = new StringBuilder();
        foreach (var raw in lines)
        {
            var line = Ascii(raw.Replace("\t", "  "));
            if (line.Length > 300) line = line[..300];
            if (batch.Length + line.Length + 1 > 1100)
            {
                Send("R " + batch, s.Peer); batch.Clear();
                PreciseDelay.Micros(1500);   // let the Cardputer drain its UDP buffer
            }
            if (batch.Length > 0) batch.Append('\n');
            batch.Append(line);
        }
        if (batch.Length > 0) Send("R " + batch, s.Peer);
        Send("RE", s.Peer);
    }

    // ------------------------------------------------------------------ receiving

    private void Receive(byte[] data, Peer peer)
    {
        if (data.Length < 6 || !data.AsSpan().StartsWith("CPR1 "u8)) return;
        int nl = Array.IndexOf(data, (byte)'\n');
        string first = Encoding.UTF8.GetString(data, 0, nl < 0 ? data.Length : nl);
        var header = first.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (header.Length < 3) return;
        string kind = header[1], devid = header[2];
        var devPeer = peer.WithPort(Proto.DevicePort);
        var now = DateTime.UtcNow;
        string Tail(int from) => string.Join(' ', header.Skip(from));

        // Note: with the Windows-firewall workaround the Cardputer may deliver each broadcast twice
        // (broadcast + unicast mirror), so HI / PAIRREQ2 / CONN / PAIROK must be idempotent.
        switch (kind)
        {
            case "HI":
            {
                bool paired = header.Length > 3 && header[3] == "1";
                string name = header.Length > 4 ? Tail(4) : devid;
                bool isNew = !_nearby.TryGetValue(devid, out var dev);
                if (dev == null) _nearby[devid] = dev = new NearbyDevice { Id = devid, Name = name, Peer = devPeer };
                // Keep PairNonce: HI and PAIRREQ2 can interleave.
                dev.Name = name; dev.Peer = devPeer; dev.Paired = paired; dev.LastSeen = now;
                if (isNew) Notify();
                break;
            }
            case "PAIRREQ2":
            {
                // "PAIRREQ2 <devid> <nonce> <name>": the Cardputer is showing a pairing code.
                if (header.Length <= 3) return;
                string name = header.Length > 4 ? Tail(4) : devid;
                if (!_nearby.TryGetValue(devid, out var dev)) _nearby[devid] = dev = new NearbyDevice { Id = devid, Name = name, Peer = devPeer };
                bool changed = dev.PairNonce != header[3];
                dev.Name = name; dev.Peer = devPeer; dev.LastSeen = now;
                dev.PairNonce = header[3]; dev.PairSeen = now;
                if (changed)
                {
                    Notify();
                    if (TestCode != null) PairWithCode(TestCode);   // tests only
                }
                break;
            }
            case "PAIROK":
            {
                // The Cardputer accepted our code and proves it derived the same key.
                if (header.Length <= 3 || !_pairAttempts.TryGetValue(devid, out var a)) return;
                if (!Crypto.Equal(Crypto.HmacHex(a.Key, "PAIRDEV" + devid + a.HostNonce), header[3])) return;
                var keyHex = Hex.Encode(a.Key);
                if (_store.Get(devid)?.KeyHex != keyHex)
                {
                    _store.Upsert(new PairedDevice(devid, a.Name, keyHex, peer.IpString));
                    WriteLog($"Paired with {a.Name}");
                }
                Send($"PAIRDONE {_hostName}", devPeer);   // the Cardputer saves only after this
                if (_nearby.TryGetValue(devid, out var nb)) { nb.Paired = true; nb.PairNonce = null; }
                _pairStatus = ($"Paired with {a.Name}", true);
                _pairStarted = null;
                Notify();
                break;
            }
            case "PAIRBAD":
                // Wrong code (only report it if no other Cardputer accepted).
                if (!_pairAttempts.Remove(devid)) return;
                _pairBad++;
                if (_pairStatus?.Ok != true && _pairAttempts.Count == 0)
                {
                    _pairStatus = ("Wrong code. Check the code on the Cardputer and try again.", false);
                    _pairStarted = null;
                    Notify();
                }
                break;
            case "CONN":
            {
                if (_store.Get(devid) == null) { Send("ERR NOTPAIRED", devPeer); return; }
                // CONN arrives both via broadcast and unicast: reuse a fresh challenge so both copies agree.
                var nonce = Crypto.RandomHex(12);
                if (_challenges.TryGetValue(devid, out var ex) && ex.Peer.SameIp(peer) && (now - ex.Time).TotalSeconds < 4) nonce = ex.Nonce;
                _challenges[devid] = (nonce, devPeer, now);
                Send($"CHAL {nonce} {_hostName}", devPeer);
                break;
            }
            case "AUTH":
            {
                if (header.Length <= 3 || _store.Get(devid) is not { } dev || !_challenges.TryGetValue(devid, out var ch)
                    || !ch.Peer.SameIp(peer) || (now - ch.Time).TotalSeconds >= 10) return;
                var expect = Crypto.HmacHex(dev.Key, "AUTH" + ch.Nonce);
                if (!Crypto.Equal(expect, header[3])) { WriteLog($"Auth failed for {devid}"); return; }
                _challenges.Remove(devid);
                BeginSession(dev, ch.Peer, ch.Nonce, claudeOnly: header.Length > 4 && header[4] == "CL");
                break;
            }
            case "C":
            {
                // "CPR1 C <devid> <seq> <hmac8>\n<body>": hmac8 = first 8 bytes (16 hex) of
                // HMAC(key, "<nonce>:<seq>:<body>"), seq strictly increasing per session.
                if (_session is not { } s || s.DeviceID != devid || !peer.SameIp(s.Peer) || header.Length < 5
                    || !ulong.TryParse(header[3], NumberStyles.None, CultureInfo.InvariantCulture, out var seq)) return;
                var body = nl >= 0 ? data.AsSpan(nl + 1).ToArray() : Array.Empty<byte>();
                var msg = Encoding.UTF8.GetBytes($"{s.Nonce}:{seq}:").Concat(body).ToArray();
                var expect = Crypto.HmacHex(s.Key, msg, 8);
                if (seq <= s.LastSeq || !Crypto.Equal(expect, header[4])) return;
                s.LastSeq = seq;
                s.LastHeard = now;
                foreach (var line in Encoding.UTF8.GetString(body).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    HandleCommand(line, s);
                    if (_session != s) break;
                }
                break;
            }
        }
    }

    // ------------------------------------------------------------------ session lifecycle

    private void BeginSession(PairedDevice dev, Peer peer, string nonce, bool claudeOnly)
    {
        if (_session is { } old) { Platform.Injector.ReleaseAll(); WriteLog($"Replacing session with {old.Name}"); }
        var s = new Session(dev.Id, dev.Name, dev.Key, peer, nonce)
        {
            ClaudeOnly = claudeOnly,
            FpsCap = Math.Min(20, Settings.MaxFPS),
            Quality = Math.Min(70, Settings.MaxQuality),
            Aspect = Settings.DefaultAspect,
        };
        _session = s;
        _store.Upsert(dev with { LastIP = peer.IpString });
        Send($"SESS {_hostName}", peer);
        WriteLog($"Connected: {dev.Name} @ {peer.IpString}" + (claudeOnly ? " (Claude)" : ""));
        if (claudeOnly)
        {
            StopFrameTimer();
            StopCapture();
            s.VideoOn = false;
            Claude.RefreshLoginState();
            Notify();
            return;
        }
        Platform.Injector.UnicodeTyping = Settings.UnicodeTyping;
        if (!Platform.Injector.HasPermission) Osd("R", "ALLOW ACCESSIBILITY FOR INPUT");
        StartCapture(0);
        StartFrameTimer();
        Notify();
    }

    private void EndSession(string reason, bool notifyDevice = true)
    {
        if (_session is not { } s) return;
        if (notifyDevice) Send("BYE " + reason, s.Peer);
        Platform.Injector.ReleaseAll();
        _session = null;
        StopFrameTimer();
        StopCapture();
        WriteLog($"Disconnected {s.Name}: {reason}");
        Notify();
    }

    private void StopCapture()
    {
        _ = Task.Run(async () => { try { await Platform.Capturer.StopAsync(); } catch (Exception e) { Queue.Post(() => WriteLog("Stopping capture: " + e.Message)); } });
    }

    private void StartCapture(int displayIndex)
    {
        if (NoCapture) return;   // CPR_NOCAPTURE: tests without screen capture
        int count = Platform.Capturer.DisplayCount;
        if (count <= 0) return;
        int idx = ((displayIndex % count) + count) % count;
        if (_session != null) _session.DisplayIndex = idx;
        int fps = Settings.MaxFPS + 6;
        _restartingCapture = true;
        _ = Task.Run(async () =>
        {
            try
            {
                await Platform.Capturer.StartAsync(idx, fps);
                Queue.Post(() =>
                {
                    _restartingCapture = false;
                    if (_session is { } s) { s.Focus = null; s.ForceFrame = true; }
                    if (Platform.Capturer.Display is { } d && count > 1) Osd("O", $"MONITOR {idx + 1}/{count}: {d.Name}");
                    Notify();
                });
            }
            catch (Exception e)
            {
                Queue.Post(() =>
                {
                    _restartingCapture = false;
                    WriteLog("Screen capture failed: " + e.Message);
                    Osd("R", "SCREEN CAPTURE FAILED");
                });
            }
        });
    }

    private void StartFrameTimer()
    {
        StopFrameTimer();
        int busy = 0;
        // Coalescing: at most one tick is queued at a time, so a slow encode never piles up work.
        _frameTimer = new PreciseTicker(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5), () =>
        {
            if (Interlocked.Exchange(ref busy, 1) == 0) Queue.Post(() => { try { FrameTick(); } finally { Volatile.Write(ref busy, 0); } });
        });
    }

    private void StopFrameTimer() { _frameTimer?.Dispose(); _frameTimer = null; }

    private void Housekeeping()
    {
        var now = DateTime.UtcNow;
        foreach (var id in _nearby.Where(kv => (now - kv.Value.LastSeen).TotalSeconds >= 6).Select(kv => kv.Key).ToList()) { _nearby.Remove(id); Notify(); }
        foreach (var id in _challenges.Where(kv => (now - kv.Value.Time).TotalSeconds >= 15).Select(kv => kv.Key).ToList()) _challenges.Remove(id);
        if (_pairStarted is { } t && (now - t).TotalSeconds > 5)
        {
            _pairStarted = null;
            _pairAttempts.Clear();
            _pairStatus = ("The Cardputer didn't answer. Is it still showing the code?", false);
            Notify();
        }
        foreach (var d in _nearby.Values)
            if (d.PairNonce != null && (now - d.PairSeen).TotalSeconds > 4) { d.PairNonce = null; Notify(); }
        if (_session is { } s)
        {
            if ((now - s.LastHeard).TotalSeconds > 6) EndSession("timeout");
            else if (!s.ClaudeOnly) SendStatus(s);
        }
        SendFirewallBeacons();
        try { Claude.Housekeeping(); } catch (Exception e) { WriteLog("Claude housekeeping: " + e.Message); }
        Notify();
    }

    /// Windows Firewall without admin rights drops unsolicited inbound UDP, but lets in replies from
    /// an address we recently sent to. So once a second: announce ourselves with "WB" (the firmware
    /// then mirrors its broadcasts as unicast to us), and send "WP" to every known Cardputer so its
    /// unicast traffic counts as a reply. Firmware that doesn't know these kinds ignores them.
    private void SendFirewallBeacons()
    {
        if (_socket == null) return;
        if ((DateTime.UtcNow - _localAddrsAt).TotalSeconds > 5) RefreshLocalAddresses();
        var targets = new HashSet<IPAddress> { IPAddress.Broadcast };
        foreach (var a in _localAddrs) if (a.Broadcast != null) targets.Add(a.Broadcast);
        var wb = Encoding.UTF8.GetBytes($"{Proto.Magic} WB {_hostName}");
        foreach (var ip in targets) _socket.Send(wb, new Peer(ip, Proto.DevicePort));

        var peers = new HashSet<IPAddress>();
        foreach (var d in _nearby.Values) peers.Add(d.Peer.Address);
        if (_session != null) peers.Add(_session.Peer.Address);
        // Paired devices not heard yet: their HI may be exactly what the firewall is dropping.
        foreach (var d in _store.Devices) if (IPAddress.TryParse(d.LastIP, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) peers.Add(ip);
        var wp = Encoding.UTF8.GetBytes($"{Proto.Magic} WP");
        foreach (var ip in peers) _socket.Send(wp, new Peer(ip, Proto.DevicePort));
    }

    private void RefreshLocalAddresses()
    {
        var old = string.Join(",", _localAddrs.Select(a => a.Address));
        _localAddrs = NetInfo.LocalAddresses();
        _localAddrsAt = DateTime.UtcNow;
        if (old != string.Join(",", _localAddrs.Select(a => a.Address))) Notify();
    }

    private void SendStatus(Session s)
    {
        string app;
        try { app = Platform.Focus.FrontAppName(); } catch { app = "-"; }
        app = Ascii(string.IsNullOrEmpty(app) ? "-" : app).Replace(' ', '_');
        Send($"ST fps={Round(s.Fps)} q={s.Quality} kb={(int)s.Kbps} rtt={(int)s.RttMs} mon={s.DisplayIndex + 1}/{Platform.Capturer.DisplayCount} z={Fmt(s.Zoom)} fol={(int)s.Follow} app={app}", s.Peer);
    }

    private static int Round(double v) => (int)Math.Round(v, MidpointRounding.AwayFromZero);
    /// Like Swift's "%g": 2 -> "2", 1.25 -> "1.25".
    private static string Fmt(double z) => z.ToString("G6", CultureInfo.InvariantCulture);
    private static string FmtZoom(double z) => Fmt(z) + "x";

    // ------------------------------------------------------------------ view geometry

    private static RectD BaseRegion(Session s, DisplayInfo d)
    {
        var full = new RectD(0, 0, d.PixelWidth, d.PixelHeight);
        if (s.WindowFocus && s.WindowGlobal is { } w)
        {
            var r = d.ToPixels(w).Intersect(full);
            if (r.W > 40 && r.H > 40) return r;
        }
        return full;
    }

    private static RectD ViewRegion(Session s, RectD b)
    {
        double w = b.W, h = b.H;
        if (s.Aspect == AspectMode.Fill || s.Zoom > 1.001)
        {
            double a = (double)Proto.OutW / Proto.OutH;
            if (b.W / b.H > a) { h = b.H; w = h * a; } else { w = b.W; h = w / a; }
            w /= s.Zoom; h /= s.Zoom;
        }
        var f = s.Focus ?? new PointD(b.MidX, b.MidY);
        double x = Math.Min(Math.Max(f.X - w / 2, b.MinX), b.MaxX - w);
        double y = Math.Min(Math.Max(f.Y - h / 2, b.MinY), b.MaxY - h);
        s.Focus = new PointD(x + w / 2, y + h / 2);
        return new RectD(x, y, w, h);
    }

    /// Edge-push follow: keep the target inside the inner part of the view, smoothly.
    private static void ApplyFollow(Session s, RectD region, RectD target)
    {
        if (s.Focus is not { } f) return;
        double mx = region.W * 0.22, my = region.H * 0.22, dx = 0, dy = 0;
        if (target.MinX < region.MinX + mx) dx = target.MinX - (region.MinX + mx);
        else if (target.MaxX > region.MaxX - mx) dx = target.MaxX - (region.MaxX - mx);
        if (target.MinY < region.MinY + my) dy = target.MinY - (region.MinY + my);
        else if (target.MaxY > region.MaxY - my) dy = target.MaxY - (region.MaxY - my);
        // Jump if the target is far away (e.g. cursor teleported), else glide.
        bool far = Math.Abs(dx) > region.W * 1.5 || Math.Abs(dy) > region.H * 1.5;
        double k = far ? 1 : 0.4;
        s.Focus = new PointD(f.X + dx * k, f.Y + dy * k);
    }

    // ------------------------------------------------------------------ frame loop

    private void FrameTick()
    {
        if (_session is not { } s || !s.VideoOn || _restartingCapture) return;
        double now = Uptime;
        double interval = 1.0 / Math.Max(5, Math.Min(s.FpsCap, Settings.MaxFPS));
        if (s.Inflight is { } inf)
        {
            if (now - inf.Sent < 0.30) return;       // waiting for ACK
            s.LostFrames++; s.Inflight = null;        // assume lost
        }
        if (now - s.LastSendTime < interval) return;
        var frame = Platform.Capturer.LatestFrame();
        var d = Platform.Capturer.Display;
        if (frame == null || d == null) return;

        // Cursor & focus tracking
        var cursorG = Platform.Injector.CursorLocation;
        if (cursorG != s.LastCursor) { s.LastCursor = cursorG; s.LastCursorMove = now; }
        if (s.Follow == FollowMode.Caret && now - _lastCaretPoll > 0.15 && !_caretBusy)
        {
            // Caret lookups (UI Automation / Accessibility) can be slow: do them off the engine thread.
            _caretBusy = true; _lastCaretPoll = now;
            _ = Task.Run(() =>
            {
                RectD? r = null;
                try { r = Platform.Focus.CaretBounds(); } catch { }
                Queue.Post(() => { if (_session != null) _session.CaretGlobal = r; _caretBusy = false; });
            });
        }
        if (s.WindowFocus && now - _lastWindowPoll > 0.3)
        {
            _lastWindowPoll = now;
            try { s.WindowGlobal = Platform.Focus.FrontWindowBounds(); } catch { s.WindowGlobal = null; }
        }

        var b = BaseRegion(s, d);
        var region = ViewRegion(s, b);
        var cursorPx = d.ToPixels(cursorG);
        var cursorBox = new RectD(cursorPx.X - 2, cursorPx.Y - 2, 4, 4);
        if (s.Zoom > 1.001)
        {
            switch (s.Follow)
            {
                case FollowMode.Mouse: ApplyFollow(s, region, cursorBox); break;
                case FollowMode.Caret:
                    if (s.CaretGlobal is { } c && now - s.LastCursorMove > 0.6) ApplyFollow(s, region, d.ToPixels(c));
                    else ApplyFollow(s, region, cursorBox);
                    break;
            }
            region = ViewRegion(s, b);
        }

        bool dragging = Platform.Injector.IsDragging;
        bool showCursor = s.CursorMode switch
        {
            0 => false,
            2 => true,
            _ => s.RemoteMode || now - s.LastCursorMove < 2.0 || dragging,
        };
        var req = new RenderRequest
        {
            Region = region, Aspect = s.Aspect, Color = s.Color, Sharpen = s.Sharpen,
            Cursor = showCursor ? cursorPx : null, CursorSize = 13,
            Caret = s.Follow == FollowMode.Caret && s.CaretGlobal is { } cg ? d.ToPixels(cg) : null,
            Dragging = dragging,
        };
        var img = Platform.Renderer.Render(frame, req);
        if (img == null) return;
        var jpg = Platform.Renderer.EncodeJpeg(img, s.Quality);
        if (jpg == null) return;
        if (jpg.Length > 60_000 && Platform.Renderer.EncodeJpeg(img, Math.Max(20, s.Quality - 30)) is { } j2) jpg = j2;
        if (jpg.Length > 160_000) return;

        bool unchanged = s.LastSentData != null && jpg.AsSpan().SequenceEqual(s.LastSentData);
        if (unchanged && !s.ForceFrame && now - s.LastSendTime < 1.0) return;
        s.ForceFrame = false;
        _lastPreview = img;
        SendFrame(jpg, s, now);
        AdaptQuality(s, now);
    }

    /// Video packet: 0xAA, frame id (uint32 little-endian), chunk count, chunk index, then up to
    /// ChunkSize bytes of JPEG. The Cardputer ACKs a frame once all chunks arrived.
    private void SendFrame(byte[] jpg, Session s, double now)
    {
        s.FrameID = unchecked(s.FrameID + 1);
        if (s.FrameID == 0) s.FrameID = 1;
        int total = (jpg.Length + Proto.ChunkSize - 1) / Proto.ChunkSize;
        if (total <= 0 || total > 120) return;
        uint fid = s.FrameID;
        var pkt = new byte[7 + Proto.ChunkSize];
        pkt[0] = 0xAA;
        pkt[1] = (byte)fid; pkt[2] = (byte)(fid >> 8); pkt[3] = (byte)(fid >> 16); pkt[4] = (byte)(fid >> 24);
        pkt[5] = (byte)total;
        for (int i = 0; i < total; i++)
        {
            pkt[6] = (byte)i;
            int start = i * Proto.ChunkSize, len = Math.Min(jpg.Length, start + Proto.ChunkSize) - start;
            Buffer.BlockCopy(jpg, start, pkt, 7, len);
            _socket?.Send(pkt.AsSpan(0, 7 + len), s.Peer);
            if (Settings.PacingMicros > 0 && i + 1 < total) PreciseDelay.Micros(Settings.PacingMicros);
        }
        s.Inflight = (fid, now);
        s.LastSentData = jpg;
        s.LastSendTime = now;
        s.SentFrames++;
        s.BytesSent += jpg.Length;
        s.StatFrames++;
        s.StatBytes += jpg.Length;
        if (now - s.LastStatTime >= 1.0)
        {
            double dt = now - s.LastStatTime;
            s.Fps = s.StatFrames / dt;
            s.Kbps = s.StatBytes * 8 / 1000.0 / dt;
            s.StatFrames = 0; s.StatBytes = 0; s.LastStatTime = now;
        }
    }

    private static void HandleAck(uint fid, Session s)
    {
        if (s.Inflight is not { } inf || inf.Id != fid) return;
        double rtt = Uptime - inf.Sent;
        s.RttSum += rtt;
        s.AckedFrames++;
        s.RttMs = s.RttMs * 0.8 + rtt * 1000 * 0.2;
        s.Inflight = null;
    }

    private void AdaptQuality(Session s, double now)
    {
        if (now - s.LastAdapt <= 2.0 || s.SentFrames < 8) return;
        double loss = (double)s.LostFrames / Math.Max(1, s.SentFrames);
        double avgRtt = s.AckedFrames > 0 ? s.RttSum / s.AckedFrames : 1;
        double target = 1.0 / s.FpsCap;
        if (loss > 0.12 || avgRtt > target * 1.6) s.Quality = Math.Max(25, s.Quality - (loss > 0.3 ? 12 : 6));
        else if (loss < 0.03 && avgRtt < target * 0.9) s.Quality = Math.Min(Settings.MaxQuality, s.Quality + 4);
        s.SentFrames = 0; s.AckedFrames = 0; s.LostFrames = 0; s.RttSum = 0; s.LastAdapt = now;
    }

    // ------------------------------------------------------------------ commands from the Cardputer

    private void HandleCommand(string line, Session s)
    {
        int sp = line.IndexOf(' ');
        string cmd = sp < 0 ? line : line[..sp];
        string arg = sp < 0 ? "" : line[(sp + 1)..];
        var nums = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => double.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? (double?)v : null)
            .Where(v => v.HasValue).Select(v => v!.Value).ToList();
        int I(int k) => k < nums.Count ? (int)Math.Clamp(nums[k], int.MinValue, int.MaxValue) : 0;
        var inj = Platform.Injector;

        switch (cmd)
        {
            case "PING": break;
            case "ACK": if (uint.TryParse(arg, NumberStyles.None, CultureInfo.InvariantCulture, out var f)) HandleAck(f, s); break;
            case "VID": s.VideoOn = arg != "0"; s.ForceFrame = true; s.Inflight = null; break;
            case "KF": s.ForceFrame = true; s.Inflight = null; break;
            case "MODE": s.RemoteMode = arg == "R"; s.ForceFrame = true; Notify(); break;
            case "BYE" or "STOP": EndSession("closed on Cardputer", notifyDevice: false); break;

            // --- view ---
            case "Z+": SetZoom(s, +1); break;
            case "Z-": SetZoom(s, -1); break;
            case "Z0": s.Zoom = 1; s.Focus = null; Osd("C", "ZOOM RESET 1x"); s.ForceFrame = true; break;
            case "ZS": if (nums.Count > 0) { s.Zoom = Math.Max(1, Math.Min(24, nums[0])); Osd("C", "ZOOM " + FmtZoom(s.Zoom)); s.ForceFrame = true; } break;
            case "ZR": ReadZoom(s); break;
            case "U" or "D" or "L" or "R": Pan(s, cmd); break;
            case "F": s.Follow = (FollowMode)(((int)s.Follow + 1) % 3); Osd("C", FollowLabels[(int)s.Follow]); break;
            case "F0" or "F1" or "F2": s.Follow = (FollowMode)(cmd[1] - '0'); Osd("C", FollowLabels[(int)s.Follow]); break;
            case "S": s.Sharpen = (s.Sharpen + 1) % 3; Osd("G", new[] { "SHARPEN: OFF", "SHARPEN: NORMAL", "SHARPEN: HIGH" }[s.Sharpen]); s.ForceFrame = true; break;
            case "COL": s.Color = (ColorMode)(((int)s.Color + 1) % ColorLabels.Length); Osd("G", "COLOR: " + ColorLabels[(int)s.Color]); s.ForceFrame = true; break;
            case "ASP": s.Aspect = (AspectMode)(((int)s.Aspect + 1) % AspectLabels.Length); Osd("G", "ASPECT: " + AspectLabels[(int)s.Aspect]); s.ForceFrame = true; break;
            case "WIN":
                s.WindowFocus = !s.WindowFocus; s.Focus = null;
                try { s.WindowGlobal = Platform.Focus.FrontWindowBounds(); } catch { s.WindowGlobal = null; }
                Osd("C", s.WindowFocus ? "WINDOW FOCUS: ON" : "WINDOW FOCUS: OFF"); s.ForceFrame = true;
                break;
            case "MON": StartCapture(s.DisplayIndex + 1); Osd("O", "SWITCHING MONITOR..."); break;
            case "FPS":
            {
                var opts = new[] { 10, 15, 20, 25, 30 }.Where(x => x <= Settings.MaxFPS).ToList();
                int next = opts.Where(x => x > s.FpsCap).Select(x => (int?)x).FirstOrDefault() ?? (opts.Count > 0 ? opts[0] : 10);
                s.FpsCap = next; Osd("Y", $"FPS CAP: {next}");
                break;
            }
            case "CUR": s.CursorMode = (s.CursorMode + 1) % 3; Osd("Y", new[] { "CURSOR: HIDDEN", "CURSOR: AUTO", "CURSOR: ALWAYS" }[s.CursorMode]); s.ForceFrame = true; break;
            case "INFO": Osd("W", $"{Round(s.Fps)}FPS Q{s.Quality} {(int)s.Kbps}kbps {(int)s.RttMs}ms"); break;
            case "SHOT":
                if (Platform.Capturer.LatestFrame() is { } fr && Platform.Renderer.Png(fr) is { } png)
                {
                    var path = Path.Combine(Platform.ScreenshotDir, $"Cardputer Shot {DateTime.Now:yyyy-MM-dd 'at' HH.mm.ss}.png");
                    try { Directory.CreateDirectory(Platform.ScreenshotDir); File.WriteAllBytes(path, png); Osd("G", "SAVED TO DESKTOP"); WriteLog("Screenshot: " + path); }
                    catch { Osd("R", "SAVE FAILED"); }
                }
                break;

            // --- input ---
            case "K": if (nums.Count >= 1) inj.KeyTap(I(0), (Mods)I(1)); break;
            case "M": inj.SetHeldModifiers((Mods)I(0)); break;
            case "MM": if (nums.Count >= 2) { inj.MoveMouse(nums[0], nums[1]); s.LastCursorMove = Uptime; } break;
            case "MB": if (nums.Count >= 2) { inj.MouseButton(I(0), I(1) != 0); s.ForceFrame = true; } break;
            case "MC": inj.Click(I(0), Math.Max(1, I(1))); break;
            case "SC": if (nums.Count >= 2) inj.Scroll(nums[0], nums[1]); break;
            case "G": inj.GlobeTap(); Osd("Y", "GLOBE / FN"); break;
            case "TXT": inj.TypeText(arg); break;
            case "CC":
            {
                // CC <reqid> <VERB> <args...>  ->  "CC <reqid>\n<payload>". The Cardputer retransmits
                // with the same reqid until it gets a reply, so non-idempotent verbs are answered from
                // a per-session cache instead of being executed twice.
                var q = arg.Split(' ', 3);
                if (q.Length < 2 || !int.TryParse(q[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var rid)) break;
                string verb = q[1], rest = q.Length > 2 ? q[2] : "";
                string reply;
                if (verb != "POLL" && verb != "LIST" && verb != "INFO" && s.CcCache.TryGetValue(rid, out var cached)) reply = cached;
                else
                {
                    try { reply = Claude.Handle(verb, rest); } catch (Exception e) { reply = "err " + e.Message; }
                    if (verb != "POLL")
                    {
                        s.CcCache[rid] = reply;
                        if (s.CcCache.Count > 40) s.CcCache.Remove(s.CcCache.Keys.Min());
                    }
                }
                Send($"CC {rid}\n" + reply, s.Peer);
                break;
            }
            case "A":
            {
                string? o = null;
                try { o = Platform.Commands.Action(arg); } catch (Exception e) { WriteLog($"Action {arg} failed: {e.Message}"); }
                if (o != null) Osd("C", o); else Osd("R", "UNKNOWN ACTION");
                break;
            }
            case "X":
                WriteLog("Console: " + arg);
                try { Platform.Commands.Run(arg, lines => Queue.Post(() => SendLines(lines))); }
                catch (Exception e) { SendLines(new List<string> { "error: " + e.Message }); }
                break;
        }
    }

    private void SetZoom(Session s, int step)
    {
        int idx = Array.FindLastIndex(ZoomSteps, z => z <= s.Zoom + 0.001);
        if (idx < 0) idx = 0;
        int newIdx = Math.Max(0, Math.Min(ZoomSteps.Length - 1, idx + step));
        bool wasOne = s.Zoom <= 1.001;
        s.Zoom = ZoomSteps[newIdx];
        if (wasOne && s.Zoom > 1 && Platform.Capturer.Display is { } d && (s.Follow != FollowMode.Off || s.RemoteMode))
            s.Focus = d.ToPixels(Platform.Injector.CursorLocation);   // zoom toward the cursor
        if (s.Zoom <= 1.001) s.Focus = null;
        Osd("Y", "ZOOM " + FmtZoom(s.Zoom));
        s.ForceFrame = true;
    }

    /// One-key "read text here": zoom to a legible level around the caret (or the cursor) and follow it.
    private void ReadZoom(Session s)
    {
        if (Platform.Capturer.Display is not { } d) return;
        RectD? caret = null;
        try { caret = Platform.Focus.CaretBounds(); } catch { }
        double ideal = d.Bounds.W / 300;   // ~300 global units wide at the chosen zoom
        double z = ZoomSteps.MinBy(x => Math.Abs(x - ideal));
        if (s.Zoom > 1.001 && Math.Abs(s.Zoom - z) < 0.01)
        {
            s.Zoom = 1; s.Focus = null; Osd("C", "READ ZOOM OFF"); s.ForceFrame = true; return;
        }
        s.Zoom = Math.Max(2, z);
        var full = new RectD(0, 0, d.PixelWidth, d.PixelHeight);
        if (caret is { } c && full.Contains(d.ToPixels(new PointD(c.MidX, c.MidY))))
        {
            s.Focus = d.ToPixels(new PointD(c.MidX, c.MidY)); s.Follow = FollowMode.Caret; s.CaretGlobal = c;
            Osd("C", $"READ {FmtZoom(s.Zoom)} @ TEXT CARET");
        }
        else
        {
            s.Focus = d.ToPixels(Platform.Injector.CursorLocation); s.Follow = FollowMode.Mouse;
            Osd("C", $"READ {FmtZoom(s.Zoom)} @ MOUSE");
        }
        s.ForceFrame = true;
    }

    private void Pan(Session s, string dir)
    {
        if (Platform.Capturer.Display is not { } d) return;
        var r = ViewRegion(s, BaseRegion(s, d));
        var f = s.Focus ?? new PointD(r.MidX, r.MidY);
        f = dir switch
        {
            "U" => f with { Y = f.Y - r.H * 0.25 },
            "D" => f with { Y = f.Y + r.H * 0.25 },
            "L" => f with { X = f.X - r.W * 0.25 },
            _ => f with { X = f.X + r.W * 0.25 },
        };
        s.Focus = f;
        if (s.Follow != FollowMode.Off) { s.Follow = FollowMode.Off; Osd("Y", "PAN (FOLLOW OFF)"); }
        s.ForceFrame = true;
    }

    /// View commands available from the console ("zoom 4", "mon 2", ...). Called by the command
    /// runner on the engine queue.
    private string? ConsoleViewCommand(string line)
    {
        if (_session is not { } s) return null;
        var p = line.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length != 2 || !double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || !double.IsFinite(n)) return null;
        switch (p[0])
        {
            case "zoom" or "z": s.Zoom = Math.Max(1, Math.Min(24, n)); if (s.Zoom == 1) s.Focus = null; s.ForceFrame = true; return "zoom " + FmtZoom(s.Zoom);
            case "mon" or "monitor": StartCapture((int)n - 1); return $"monitor {(int)n}";
            case "fps": s.FpsCap = Math.Max(5, Math.Min(Settings.MaxFPS, (int)n)); return $"fps cap {s.FpsCap}";
            case "color":
                int ci = (int)n % ColorLabels.Length;
                s.Color = ci >= 0 ? (ColorMode)ci : ColorMode.Normal; s.ForceFrame = true; return "color " + ColorLabels[(int)s.Color];
            case "sharp": s.Sharpen = Math.Max(0, Math.Min(2, (int)n)); s.ForceFrame = true; return $"sharpen {s.Sharpen}";
            case "quality" or "q": s.Quality = Math.Max(20, Math.Min(95, (int)n)); return $"quality {s.Quality}";
            default: return null;
        }
    }
}

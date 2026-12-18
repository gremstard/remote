// UDP endpoint, local interface info and a precise ticker (port of the UDPSocket in Protocol.swift).
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace CardputerRemote;

/// UDP socket bound to 0.0.0.0:port with broadcast enabled. A background thread receives datagrams
/// and posts them to `queue`, so the handler always runs on the engine thread.
public sealed class UdpEndpoint : IDisposable
{
    private readonly Socket _sock;
    private readonly Thread _rx;
    private volatile bool _closed;

    public UdpEndpoint(int port, SerialQueue queue, Action<byte[], Peer> handler)
    {
        _sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            // Windows: make a second copy fail to bind instead of silently sharing the port.
            if (OperatingSystem.IsWindows()) _sock.ExclusiveAddressUse = true;
            _sock.EnableBroadcast = true;
            _sock.SendBufferSize = 2 * 1024 * 1024;
            _sock.ReceiveBufferSize = 2 * 1024 * 1024;
            // Windows reports an ICMP "port unreachable" for an earlier send as a ConnectionReset
            // error on the next receive; SIO_UDP_CONNRESET = false turns that off.
            if (OperatingSystem.IsWindows()) _sock.IOControl(-1744830452, new byte[] { 0, 0, 0, 0 }, null);
            _sock.Bind(new IPEndPoint(IPAddress.Any, port));
            // Wake up regularly so Dispose() can stop the thread: closing a socket does not reliably
            // interrupt a blocking receive on every OS (it hangs on macOS).
            _sock.ReceiveTimeout = 250;
        }
        catch (SocketException e)
        {
            _sock.Dispose();
            if (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
                throw new InvalidOperationException($"UDP port {port} is in use (is another copy of Cardputer Remote running?)", e);
            throw new InvalidOperationException($"Cannot open UDP port {port}: {e.Message}", e);
        }
        _rx = new Thread(() => ReceiveLoop(queue, handler)) { IsBackground = true, Name = "udp-rx", Priority = ThreadPriority.AboveNormal };
        _rx.Start();
    }

    private void ReceiveLoop(SerialQueue queue, Action<byte[], Peer> handler)
    {
        var buf = new byte[2048];
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        while (!_closed)
        {
            int n;
            try { n = _sock.ReceiveFrom(buf, ref from); }
            catch (SocketException) { if (_closed) return; continue; }   // e.g. ConnectionReset on older stacks
            catch (ObjectDisposedException) { return; }
            if (n <= 0) continue;
            var data = buf.AsSpan(0, n).ToArray();
            var ep = (IPEndPoint)from;
            var peer = new Peer(ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address, ep.Port);
            queue.Post(() => handler(data, peer));
        }
    }

    public bool Send(ReadOnlySpan<byte> data, Peer to)
    {
        try { return _sock.SendTo(data, SocketFlags.None, to.EndPoint) == data.Length; }
        catch (SocketException) { return false; }   // unreachable network, no route for broadcast...
        catch (ObjectDisposedException) { return false; }
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        if (Thread.CurrentThread != _rx) _rx.Join(1000);
        _sock.Dispose();
    }
}

/// One local IPv4 interface address.
public sealed record LocalAddress(string Interface, IPAddress Address, IPAddress? Broadcast);

public static class NetInfo
{
    /// Up, non-loopback IPv4 addresses (link-local 169.254/16 skipped) with their directed broadcast.
    public static List<LocalAddress> LocalAddresses()
    {
        var list = new List<LocalAddress>();
        NetworkInterface[] nics;
        try { nics = NetworkInterface.GetAllNetworkInterfaces(); } catch { return list; }
        foreach (var nic in nics)
        {
            try
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    var a = ua.Address;
                    if (a.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(a)) continue;
                    var b = a.GetAddressBytes();
                    if (b[0] == 169 && b[1] == 254) continue;
                    list.Add(new LocalAddress(nic.Name, a, DirectedBroadcast(a, PrefixLength(ua))));
                }
            }
            catch { /* some virtual adapters throw on GetIPProperties */ }
        }
        return list;
    }

    private static int PrefixLength(UnicastIPAddressInformation ua)
    {
        try { if (ua.PrefixLength > 0) return ua.PrefixLength; } catch (PlatformNotSupportedException) { }
        try
        {
            var m = ua.IPv4Mask?.GetAddressBytes();
            if (m != null && m.Length == 4) { uint v = (uint)(m[0] << 24 | m[1] << 16 | m[2] << 8 | m[3]); return System.Numerics.BitOperations.PopCount(v); }
        }
        catch (PlatformNotSupportedException) { }
        return 24;   // best guess for a home network
    }

    /// address | ~mask; null for /31 and /32 (no broadcast on point-to-point links).
    public static IPAddress? DirectedBroadcast(IPAddress a, int prefix)
    {
        if (prefix <= 0 || prefix >= 31) return null;
        var b = a.GetAddressBytes();
        uint ip = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
        uint mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
        uint bc = ip | ~mask;
        return new IPAddress(new[] { (byte)(bc >> 24), (byte)(bc >> 16), (byte)(bc >> 8), (byte)bc });
    }

    /// Addresses for display in the UI.
    public static List<string> LocalIPv4Strings() => LocalAddresses().Select(a => a.Address.ToString()).Distinct().ToList();
}

/// Fires `action` every `period` from a dedicated thread with ~1 ms accuracy (a System.Threading.Timer
/// on Windows ticks at 15.6 ms). Used for the 5 ms frame loop; the action should just post to a queue.
public sealed class PreciseTicker : IDisposable
{
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

    private volatile bool _stop;
    private readonly bool _hiRes;

    public PreciseTicker(TimeSpan first, TimeSpan period, Action action)
    {
        if (OperatingSystem.IsWindows()) { try { timeBeginPeriod(1); _hiRes = true; } catch { } }   // makes Sleep(1) ~1 ms
        var t = new Thread(() =>
        {
            var sw = Stopwatch.StartNew();
            long per = (long)(period.TotalSeconds * Stopwatch.Frequency);
            long next = (long)(first.TotalSeconds * Stopwatch.Frequency);
            while (!_stop)
            {
                long now = sw.ElapsedTicks;
                if (now < next) { Thread.Sleep(1); continue; }
                try { action(); } catch (Exception e) { Console.Error.WriteLine("ticker: " + e); }
                next += per;
                if (next < now) next = now + per;   // fell behind (sleep/suspend): don't burst
            }
        }) { IsBackground = true, Name = "ticker", Priority = ThreadPriority.AboveNormal };
        t.Start();
    }

    public void Dispose()
    {
        if (_stop) return;
        _stop = true;
        if (_hiRes) { try { timeEndPeriod(1); } catch { } }
    }
}

internal static class PreciseDelay
{
    /// Busy-waits for short pauses (packet pacing); Thread.Sleep cannot do microseconds.
    public static void Micros(int us)
    {
        if (us <= 0) return;
        long end = Stopwatch.GetTimestamp() + us * Stopwatch.Frequency / 1_000_000;
        var sw = new SpinWait();
        while (Stopwatch.GetTimestamp() < end) { if (us > 1000) Thread.Yield(); else sw.SpinOnce(-1); }
    }
}

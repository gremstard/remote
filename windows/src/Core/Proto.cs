// Wire protocol shared with the Cardputer firmware (port of mac/.../Protocol.swift).
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace CardputerRemote;

public static class Proto
{
    public const int DevicePort = 1234;   // Cardputer listens here
    public const int HostPort = 1235;     // this app listens here
    public const string Magic = "CPR1";
    public const int ChunkSize = 1400;    // JPEG bytes per 0xAA video packet
    public const int OutW = 240;
    public const int OutH = 135;
}

public static class Hex
{
    public static string Encode(ReadOnlySpan<byte> b) => Convert.ToHexStringLower(b);

    /// Null when the string is not an even-length hex string.
    public static byte[]? Decode(string hex)
    {
        if (hex.Length % 2 != 0) return null;
        try { return Convert.FromHexString(hex); } catch (FormatException) { return null; }
    }
}

public static class Crypto
{
    public static byte[] Hmac(byte[] key, string message) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(message));
    public static byte[] Hmac(byte[] key, byte[] message) => HMACSHA256.HashData(key, message);

    /// Lower-case hex of the first `bytes` bytes of HMAC-SHA256(key, message).
    public static string HmacHex(byte[] key, string message, int bytes = 32) => Hex.Encode(Hmac(key, message).AsSpan(0, bytes));
    public static string HmacHex(byte[] key, byte[] message, int bytes = 32) => Hex.Encode(Hmac(key, message).AsSpan(0, bytes));

    /// Constant-time comparison of two hex strings (case-insensitive; empty never matches).
    public static bool Equal(string a, string b)
    {
        var x = Encoding.ASCII.GetBytes(a.ToLowerInvariant());
        var y = Encoding.ASCII.GetBytes(b.ToLowerInvariant());
        if (x.Length != y.Length || x.Length == 0) return false;
        return CryptographicOperations.FixedTimeEquals(x, y);
    }

    public static string RandomHex(int n) => Hex.Encode(RandomNumberGenerator.GetBytes(n));
    public static byte[] RandomBytes(int n) => RandomNumberGenerator.GetBytes(n);
}

/// An IPv4 peer address.
public readonly record struct Peer(IPAddress Address, int Port)
{
    public IPEndPoint EndPoint => new(Address, Port);
    public string IpString => Address.ToString();
    public bool SameIp(Peer o) => Address.Equals(o.Address);
    public Peer WithPort(int port) => new(Address, port);
    public override string ToString() => $"{Address}:{Port}";
}

public static class Jpeg
{
    /// Drops APP1..APP15 and COM segments from a baseline JPEG (the Cardputer's decoder and the
    /// packet budget both prefer a minimal header). Everything from SOS on is copied verbatim.
    /// Port of FrameRenderer.stripMetadata; returns the input unchanged if it is not a JPEG.
    public static byte[] StripMetadata(byte[] b)
    {
        if (b.Length <= 4 || b[0] != 0xFF || b[1] != 0xD8) return b;
        var outp = new MemoryStream(b.Length);
        outp.Write(b, 0, 2);
        int i = 2;
        while (i + 4 <= b.Length)
        {
            if (b[i] != 0xFF) break;
            byte marker = b[i + 1];
            if (marker == 0xDA) break; // start of scan: copy the rest verbatim
            int len = b[i + 2] << 8 | b[i + 3];
            bool junk = (marker >= 0xE1 && marker <= 0xEF) || marker == 0xFE;
            if (!junk) outp.Write(b, i, Math.Min(b.Length, i + 2 + len) - i);
            i += 2 + len;
        }
        if (i < b.Length) outp.Write(b, i, b.Length - i);
        return outp.ToArray();
    }
}

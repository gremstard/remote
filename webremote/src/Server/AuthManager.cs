using System.Security.Cryptography;
using System.Text;

namespace WebRemote.Server;

public enum LoginResult { Ok, WrongCode, LockedOut }

/// <summary>Access-code check with lockout, and the single valid session token.</summary>
public sealed class AuthManager
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan LockoutTime = TimeSpan.FromSeconds(60);
    const int GlobalMaxFailures = 20;

    readonly object _lock = new();
    readonly Dictionary<string, (int Count, DateTime FirstFail, DateTime LockedUntil)> _fails = new();
    (int Count, DateTime LockedUntil) _global;
    string _code;
    string? _token;
    Func<DateTime> _now = () => DateTime.UtcNow;

    public AuthManager(string code) { _code = code; }

    public string Code
    {
        get { lock (_lock) return _code; }
        set { lock (_lock) { _code = value; _token = null; } }
    }

    public static string NewCode() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    public LoginResult TryLogin(string clientIp, string? code, out string? token, out TimeSpan retryAfter, out int remaining)
    {
        token = null; retryAfter = TimeSpan.Zero; remaining = 0;
        lock (_lock)
        {
            var now = _now();
            if (_global.LockedUntil > now) { retryAfter = _global.LockedUntil - now; return LoginResult.LockedOut; }
            _fails.TryGetValue(clientIp, out var f);
            if (f.LockedUntil > now) { retryAfter = f.LockedUntil - now; return LoginResult.LockedOut; }

            var a = Encoding.UTF8.GetBytes((code ?? "").Trim());
            var b = Encoding.UTF8.GetBytes(_code);
            // FixedTimeEquals is constant time for equal lengths; compare hashes so length does not leak either.
            bool ok = CryptographicOperations.FixedTimeEquals(SHA256.HashData(a), SHA256.HashData(b));
            if (ok)
            {
                _fails.Remove(clientIp);
                token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                _token = token;
                return LoginResult.Ok;
            }

            if (f.Count == 0 || now - f.FirstFail > LockoutTime) f = (0, now, DateTime.MinValue);
            f.Count++;
            if (f.Count >= MaxFailures) { f.LockedUntil = now + LockoutTime; f.Count = 0; retryAfter = LockoutTime; }
            _fails[clientIp] = f;
            remaining = f.LockedUntil > now ? 0 : MaxFailures - f.Count;

            _global.Count++;
            if (_global.Count >= GlobalMaxFailures) { _global = (0, now + LockoutTime); }
            return f.LockedUntil > now ? LoginResult.LockedOut : LoginResult.WrongCode;
        }
    }

    public bool IsValidToken(string? token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        lock (_lock)
        {
            if (_token is null) return false;
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(token), Encoding.ASCII.GetBytes(_token))
                   && token.Length == _token.Length;
        }
    }

    public void RevokeAll() { lock (_lock) _token = null; }
}

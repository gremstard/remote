using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace WebRemote.Server;

public sealed class RemoteServerOptions
{
    public int Port { get; set; } = 8080;
    public string AccessCode { get; set; } = AuthManager.NewCode();
}

/// <summary>Kestrel host: GET / (page), POST /login, GET /api/state, GET /ws. Nothing else is served.</summary>
public sealed class RemoteServer : IAsyncDisposable
{
    public const string CookieName = "wr_session";

    readonly IScreenSource _screen;
    readonly IInputSink _input;
    readonly Action<string> _log;
    readonly byte[] _page;
    WebApplication? _app;
    ClientSession? _current;
    readonly object _sessLock = new();

    public AuthManager Auth { get; }
    public int Port { get; }
    public bool IsRunning => _app != null;

    /// <summary>Raised (on a thread-pool thread) when the controlling client connects or disconnects.</summary>
    public event Action? ClientChanged;
    public string? ClientAddress => _current?.RemoteIp;

    public RemoteServer(IScreenSource screen, IInputSink input, RemoteServerOptions options, Action<string>? log = null)
    {
        _screen = screen; _input = input; _log = log ?? (_ => { });
        Port = options.Port;
        Auth = new AuthManager(options.AccessCode);
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("WebRemote.index.html")
                      ?? throw new InvalidOperationException("embedded page missing");
        using var ms = new MemoryStream(); s.CopyTo(ms); _page = ms.ToArray();
    }

    internal void Log(string msg) => _log(msg);

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = "Production",
        });
        builder.Logging.ClearProviders();
        // The host must not hook Ctrl+C/SIGTERM: the embedding app owns its lifetime.
        builder.Services.AddSingleton<IHostLifetime, NoopHostLifetime>();
        builder.WebHost.UseKestrel(o =>
        {
            o.AddServerHeader = false;
            o.Limits.MaxRequestBodySize = 64 * 1024;
            o.ListenAnyIP(Port); // 0.0.0.0 (and [::] where available)
        });
        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });

        app.Use(async (ctx, next) =>
        {
            var h = ctx.Response.Headers;
            h["X-Content-Type-Options"] = "nosniff";
            h["X-Frame-Options"] = "DENY";
            h["Referrer-Policy"] = "no-referrer";
            h["Cache-Control"] = "no-store";
            await next();
        });

        app.MapGet("/", (HttpContext ctx) =>
        {
            var host = ctx.Request.Host.Value ?? "";
            ctx.Response.Headers["Content-Security-Policy"] =
                "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: blob:; " +
                $"connect-src 'self' ws://{host}; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            return Results.Bytes(_page, "text/html; charset=utf-8");
        });
        app.MapGet("/favicon.ico", () => Results.NoContent());
        app.MapGet("/api/state", (HttpContext ctx) =>
            Results.Json(new { authed = Auth.IsValidToken(ctx.Request.Cookies[CookieName]) }));
        app.MapPost("/login", (Func<HttpContext, Task<IResult>>)HandleLogin);
        app.Map("/ws", HandleWebSocket);
        app.MapFallback((HttpContext ctx) => Results.NotFound());

        await app.StartAsync();
        _app = app;
        _log($"Server listening on 0.0.0.0:{Port}");
    }

    async Task<IResult> HandleLogin(HttpContext ctx)
    {
        if (!SameOriginOrNone(ctx)) return Results.StatusCode(403);
        string? code = null;
        try
        {
            if (ctx.Request.HasFormContentType) code = (await ctx.Request.ReadFormAsync())["code"];
            else
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                if (doc.RootElement.TryGetProperty("code", out var c)) code = c.GetString();
            }
        }
        catch { return Results.BadRequest(new { error = "Bad request" }); }

        var ip = ClientIp(ctx);
        var r = Auth.TryLogin(ip, code, out var token, out var retry, out var remaining);
        switch (r)
        {
            case LoginResult.Ok:
                ctx.Response.Cookies.Append(CookieName, token!, new CookieOptions
                {
                    HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", Secure = false, IsEssential = true,
                });
                _log($"Login OK from {ip}");
                // A new login takes over: the old controller (if any) is kicked when the new socket connects,
                // and its token is already invalid now.
                KickCurrent("takenover");
                return Results.Json(new { ok = true });
            case LoginResult.LockedOut:
                _log($"Login from {ip} locked out ({(int)Math.Ceiling(retry.TotalSeconds)} s)");
                ctx.Response.Headers["Retry-After"] = ((int)Math.Ceiling(retry.TotalSeconds)).ToString();
                return Results.Json(new { error = "Too many wrong codes. Try again later.", retryAfter = (int)Math.Ceiling(retry.TotalSeconds) }, statusCode: 429);
            default:
                _log($"Wrong access code from {ip}");
                return Results.Json(new { error = "Wrong access code.", remaining }, statusCode: 401);
        }
    }

    static string ClientIp(HttpContext ctx)
    {
        var a = ctx.Connection.RemoteIpAddress;
        if (a == null) return "?";
        return a.IsIPv4MappedToIPv6 ? a.MapToIPv4().ToString() : a.ToString();
    }

    /// <summary>Origin must be absent (non-browser client) or match Host.</summary>
    static bool SameOriginOrNone(HttpContext ctx)
    {
        var origin = ctx.Request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin)) return true;
        return OriginMatchesHost(origin, ctx.Request.Host.Value);
    }

    static bool OriginMatchesHost(string origin, string? host)
    {
        if (string.IsNullOrEmpty(host) || !Uri.TryCreate(origin, UriKind.Absolute, out var o)) return false;
        if (o.Scheme != "http" && o.Scheme != "https") return false;
        return string.Equals(o.Authority, host, StringComparison.OrdinalIgnoreCase);
    }

    async Task HandleWebSocket(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
        // Browsers always send Origin on WebSocket; require it and require it to match Host (blocks CSWSH).
        if (!OriginMatchesHost(ctx.Request.Headers.Origin.ToString(), ctx.Request.Host.Value))
        { ctx.Response.StatusCode = 403; return; }
        if (!Auth.IsValidToken(ctx.Request.Cookies[CookieName])) { ctx.Response.StatusCode = 401; return; }

        var ip = ClientIp(ctx);
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        var session = new ClientSession(this, ws, ip, _screen, _input);
        ClientSession? old;
        lock (_sessLock) { old = _current; _current = session; }
        if (old != null) await old.KickAsync("takenover");
        _log($"Client connected: {ip}");
        ClientChanged?.Invoke();
        try { await session.RunAsync(ctx.RequestAborted); }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
        catch (Exception ex) { _log("Session error: " + ex.Message); }
        finally
        {
            try { _input.ReleaseAll(); } catch { }
            bool wasCurrent;
            lock (_sessLock) { wasCurrent = _current == session; if (wasCurrent) _current = null; }
            _log($"Client disconnected: {ip}");
            if (wasCurrent) ClientChanged?.Invoke();
        }
    }

    void KickCurrent(string reason)
    {
        ClientSession? s;
        lock (_sessLock) s = _current;
        if (s != null) _ = s.KickAsync(reason);
    }

    /// <summary>Disconnect the controlling client and invalidate its session (it must log in again).</summary>
    public void DisconnectClient()
    {
        Auth.RevokeAll();
        KickCurrent("disconnected");
    }

    /// <summary>Set a new access code. Existing sessions are revoked.</summary>
    public void SetAccessCode(string code)
    {
        Auth.Code = code;
        KickCurrent("disconnected");
    }

    public async Task StopAsync()
    {
        var app = _app; _app = null;
        if (app == null) return;
        KickCurrent("disconnected");
        try { await app.StopAsync(TimeSpan.FromSeconds(3)); } catch { }
        await app.DisposeAsync();
        _log("Server stopped");
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    internal IReadOnlyList<MonitorInfo> Monitors()
    {
        try { return _screen.GetMonitors(); } catch { return Array.Empty<MonitorInfo>(); }
    }
}


sealed class NoopHostLifetime : IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using AirBridge.Server.Controllers;
using AirBridge.Server.Networking;
using AirBridge.Server.Security;
using AirBridge.Server.Transfers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AirBridge.Server.Services;

public sealed record ServerStatus(bool Running, bool Starting, int? Port, string? Url, IReadOnlyList<string> BoundAddresses, string? Error);

/// <summary>
/// The LAN-facing Kestrel server. It binds to this laptop's private IPv4 addresses
/// only (never 0.0.0.0, never public interfaces) and re-binds automatically when
/// the network changes. Everything except the phone web app and the pairing
/// handshake requires a paired-device session.
/// </summary>
public sealed class AirBridgeServer : IAsyncDisposable
{
    const int PortAttempts = 20;

    public IServerConfig Config { get; }
    public SessionStore Sessions { get; }
    public PairingManager Pairing { get; }
    public TransferManager Transfers { get; }
    public NetworkMonitor Network { get; }
    public DeviceHub Hub { get; }
    public ChannelManager Channels { get; }

    readonly ILoggerFactory _loggers;
    readonly ILogger _log;
    readonly IReadOnlyList<IPAddress>? _fixedBind;
    readonly SemaphoreSlim _lifecycle = new(1, 1);
    WebApplication? _app;
    HashSet<string> _bound = [];
    int _preferredPort;
    string? _error;
    bool _starting;

    public int? Port { get; private set; }
    public bool Running => _app is not null;
    public bool LanClientSeen { get; private set; }

    public event Action? Changed;

    /// <param name="fixedBind">Tests only: listen on these addresses instead of the LAN interfaces.</param>
    public AirBridgeServer(IServerConfig config, SessionStore sessions, PairingManager pairing, TransferManager transfers,
        NetworkMonitor network, ILoggerFactory loggers, IReadOnlyList<IPAddress>? fixedBind = null)
    {
        Config = config;
        Sessions = sessions;
        Pairing = pairing;
        Transfers = transfers;
        Network = network;
        _loggers = loggers;
        _log = loggers.CreateLogger("AirBridge.Server");
        _fixedBind = fixedBind;
        Channels = new ChannelManager(sessions, () => config.IdleTimeout, () => config.ConfirmEveryConnection, () => config.BindToPairedAddress);
        Hub = new DeviceHub(pairing, Channels, DeviceSnapshot, _log);

        pairing.Paired += (info, credential) =>
        {
            var rec = sessions.Create(info.DeviceName, info.Platform, info.Ip, credential);
            pairing.AttachDevice(info.Id, rec.Id);
            _log.LogInformation("Device paired ({Platform})", rec.Platform);
        };
        pairing.Changed += Raise;
        sessions.Changed += Raise;
        sessions.Revoked += id =>
        {
            Hub.NotifyRevoked(id);          // sealed with the connection keys…
            Channels.CloseDevice(id);       // …which are wiped right after
            transfers.AbortDevice(id, "The device was disconnected");
        };
        Channels.Changed += Raise;
        Hub.ConnectionsChanged += Raise;
        transfers.Changed += id => { Hub.QueueState(id); Raise(); };
        network.Changed += (state, primaryChanged) => _ = OnNetworkChangedAsync(primaryChanged);
    }

    void Raise() => Changed?.Invoke();

    public ServerStatus Status => new(Running, _starting, Port, UrlFor(Network.State.Primary?.Address), _bound.ToList(), _error);

    public string? UrlFor(string? address) => address is not null && Port is { } p ? $"{(_https ? "https" : "http")}://{address}:{p}" : null;
    bool _https;

    public IReadOnlySet<string> AllowedHosts()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Port is not { } p) return set;
        foreach (var h in _bound.Append("localhost").Append("127.0.0.1")) set.Add($"{h}:{p}");
        return set;
    }

    public IReadOnlyList<DeviceInfo> Devices()
    {
        var ifaces = Network.State.Interfaces;
        return Sessions.List().Select(s => new DeviceInfo(s.Id, s.Name, s.Platform, s.LastIp, Hub.IsConnected(s.Id), s.PairedAt,
            s.LastSeen, s.ExpiresAt, NetworkMonitor.IsInLocalSubnet(s.LastIp, ifaces), s.QuickSaveAllowed, s.PairedIp)).ToList();
    }

    public DeviceSnapshot? DeviceSnapshot(string deviceId)
    {
        var d = Sessions.Get(deviceId);
        if (d is null) return null;
        return new DeviceSnapshot(Config.DeviceName, new DeviceSnapshotDevice(d.Id, d.Name, d.ExpiresAt), Transfers.ListForDevice(deviceId),
            Config.InPageDownloadLimit, Config.QuickSave && d.QuickSaveAllowed, Config.Language, Config.RequireEncryption);
    }

    /// <summary>Files sent to this device are encrypted unless both the laptop setting and the phone's switch are off.</summary>
    public bool WantsEncryption(string deviceId) =>
        Config.RequireEncryption || Channels.ForDevice(deviceId).All(s => s.PrefersEncryption);

    /// <summary>
    /// Stop Sharing (panic button): cancels every transfer, ends every secure connection (wiping its
    /// keys), clears pending pairing requests and stops listening on the network.
    /// </summary>
    public async Task StopSharingAsync()
    {
        _log.LogInformation("Stop Sharing requested");
        await StopAsync("Sharing was stopped on the laptop");
        Channels.CloseAll();
    }

    /// <summary>Pushes fresh state to every phone (e.g. after Quick Save or language changes).</summary>
    public void BroadcastState() => Hub.QueueState(null);

    /// <summary>
    /// The private LAN addresses plus loopback (for local diagnostics). Never a wildcard address,
    /// so the server is never exposed on public or unexpected interfaces; with no network it
    /// listens on loopback only and re-binds as soon as Wi-Fi comes back.
    /// </summary>
    List<IPAddress> DesiredAddresses() =>
        _fixedBind?.ToList() ?? Network.State.Interfaces.Select(i => IPAddress.Parse(i.Address)).Append(IPAddress.Loopback).Distinct().ToList();

    // ------------------------------------------------------------------ lifecycle

    public async Task<int> StartAsync(int preferredPort)
    {
        await _lifecycle.WaitAsync();
        try { return await StartLockedAsync(preferredPort); }
        finally { _lifecycle.Release(); }
    }

    async Task<int> StartLockedAsync(int preferredPort)
    {
        if (_app is not null) return Port!.Value;
        _preferredPort = preferredPort;
        _starting = true;
        _error = null;
        Raise();
        try
        {
            var addresses = DesiredAddresses();
            Exception? last = null;
            var candidates = Enumerable.Range(preferredPort, PortAttempts).Where(p => p is > 0 and < 65536).ToList();
            foreach (var port in candidates)
            {
                try
                {
                    var app = Build(addresses, port);
                    await app.StartAsync();
                    _app = app;
                    Port = port;
                    _bound = addresses.Select(a => a.ToString()).ToHashSet();
                    LanClientSeen = false;
                    Transfers.CleanupPartials();
                    _log.LogInformation("Listening on {Addresses} port {Port}", string.Join(", ", _bound), port);
                    return port;
                }
                catch (Exception e) when (IsPortUnavailable(e))
                {
                    last = e;
                }
            }
            throw last ?? new IOException("No free port");
        }
        catch (Exception e)
        {
            _error = e.Message;
            _log.LogError(e, "Server failed to start");
            throw;
        }
        finally
        {
            _starting = false;
            Raise();
        }
    }

    static bool IsPortUnavailable(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
            if (e is AddressInUseException || e is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied })
                return true;
        return false;
    }

    public async Task StopAsync(string reason = "Sharing was stopped on the laptop")
    {
        await _lifecycle.WaitAsync();
        try { await StopLockedAsync(reason, clearPairing: true); }
        finally { _lifecycle.Release(); }
    }

    async Task StopLockedAsync(string reason, bool clearPairing)
    {
        if (_app is null) return;
        Transfers.AbortAll(reason);
        if (clearPairing) Pairing.ClearAll();
        await Hub.CloseAllAsync();
        Channels.CloseAll();
        var app = _app;
        _app = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await app.StopAsync(cts.Token);
        }
        catch { }
        await app.DisposeAsync();
        Port = null;
        _bound = [];
        _log.LogInformation("Server stopped");
        Raise();
    }

    public async Task<int> RestartAsync(int? port = null)
    {
        await _lifecycle.WaitAsync();
        try
        {
            await StopLockedAsync("The server was restarted", clearPairing: false);
            return await StartLockedAsync(port ?? _preferredPort);
        }
        finally { _lifecycle.Release(); }
    }

    async Task OnNetworkChangedAsync(bool primaryChanged)
    {
        Raise();
        if (_app is null || _fixedBind is not null) return;
        var desired = DesiredAddresses().Select(a => a.ToString()).ToHashSet();
        if (desired.SetEquals(_bound)) return;
        // Re-bind to the new addresses. Keep the same port so phones reconnect to the same URL scheme.
        var busy = Transfers.List().Any(t => t.Status is TransferStatus.Transferring);
        if (!primaryChanged && busy && desired.IsSupersetOf(_bound)) return; // a new extra interface can wait
        _log.LogInformation("Network changed – rebinding to {Addresses}", string.Join(", ", desired));
        try { await RestartAsync(Port ?? _preferredPort); }
        catch (Exception e) { _log.LogError(e, "Rebind failed"); }
    }

    // ------------------------------------------------------------------ pipeline

    WebApplication Build(IReadOnlyList<IPAddress> addresses, int port)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ApplicationName = "AirBridge", ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_loggers);
        builder.Services.AddRouting();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 256 * 1024; // lifted per-request for uploads only
            k.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);
            k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(30);
            k.Limits.MinRequestBodyDataRate = new Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate(100, TimeSpan.FromSeconds(30));
            var cert = Config.HttpsCertificate;
            _https = cert is not null;
            foreach (var a in addresses)
                if (cert is null) k.Listen(a, port);
                else k.Listen(a, port, o => o.UseHttps(cert));
        });
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = 429;
            o.OnRejected = async (c, ct) =>
            {
                c.HttpContext.Response.Headers.RetryAfter = "60";
                await c.HttpContext.Response.WriteAsJsonAsync(new { error = "Too many requests – slow down and try again shortly." }, ct);
            };
            static string Key(HttpContext c) => RequestGuards.ClientIp(c);
            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(c =>
                RateLimitPartition.GetFixedWindowLimiter(Key(c), _ => new FixedWindowRateLimiterOptions { PermitLimit = 1200, Window = TimeSpan.FromMinutes(1) }));
            o.AddPolicy("pair", c => RateLimitPartition.GetFixedWindowLimiter(Key(c), _ => new FixedWindowRateLimiterOptions { PermitLimit = 6, Window = TimeSpan.FromMinutes(1) }));
            o.AddPolicy("confirm", c => RateLimitPartition.GetFixedWindowLimiter(Key(c), _ => new FixedWindowRateLimiterOptions { PermitLimit = 12, Window = TimeSpan.FromMinutes(1) }));
            o.AddPolicy("open", c => RateLimitPartition.GetFixedWindowLimiter(Key(c), _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1) }));
            o.AddPolicy("ticket", c => RateLimitPartition.GetFixedWindowLimiter(Key(c), _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1) }));
        });

        var app = builder.Build();

        // 1. Local network only.
        app.Use(async (ctx, next) =>
        {
            if (!RequestGuards.IsLanClient(ctx))
            {
                ctx.Response.StatusCode = 403;
                await ctx.Response.WriteAsJsonAsync(new { error = "AirBridge only accepts connections from the local network." });
                return;
            }
            if (!LanClientSeen && ctx.Connection.RemoteIpAddress is { } ip && !IPAddress.IsLoopback(LanAddress.Normalize(ip)))
            {
                LanClientSeen = true;
                Raise();
            }
            await next();
        });
        // 2. Host / Origin validation + security headers.
        app.Use(async (ctx, next) =>
        {
            if (RequestGuards.CheckHostAndOrigin(ctx.Request, AllowedHosts()) is { } reason)
            {
                ctx.Response.StatusCode = 403;
                await ctx.Response.WriteAsJsonAsync(new { error = reason });
                return;
            }
            RequestGuards.AddSecurityHeaders(ctx.Response);
            if (ctx.Request.Path.StartsWithSegments("/api")) ctx.Response.Headers.CacheControl = "no-store";
            await next();
        });
        // 3. Errors → JSON.
        app.Use(async (ctx, next) =>
        {
            try { await next(); }
            catch (TransferException e)
            {
                if (ctx.Response.HasStarted) { ctx.Abort(); return; }
                ctx.Response.Clear();
                RequestGuards.AddSecurityHeaders(ctx.Response);
                ctx.Response.StatusCode = e.Status;
                var body = new Dictionary<string, object?> { ["error"] = e.Message };
                if (e.Extra is not null) foreach (var p in e.Extra.GetType().GetProperties()) body[p.Name] = p.GetValue(e.Extra);
                await ctx.Response.WriteAsJsonAsync(body, Json.Options);
            }
            catch (BadHttpRequestException e)
            {
                if (ctx.Response.HasStarted) { ctx.Abort(); return; }
                ctx.Response.StatusCode = e.StatusCode;
                await ctx.Response.WriteAsJsonAsync(new { error = "Bad request" });
            }
            catch (Exception e) when (!ctx.RequestAborted.IsCancellationRequested)
            {
                _log.LogError("Request to {Endpoint} failed ({Error})", ctx.GetEndpoint()?.DisplayName ?? "?", e.GetType().Name);
                if (ctx.Response.HasStarted) { ctx.Abort(); return; }
                ctx.Response.StatusCode = 500;
                await ctx.Response.WriteAsJsonAsync(new { error = "Internal error" });
            }
        });
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });
        app.UseRouting();
        app.UseRateLimiter(); // after routing so per-endpoint policies apply

        app.MapGet("/api/health", () => Results.Json(new { ok = true, app = "AirBridge", version = Config.AppVersion, name = Config.DeviceName, server = Config.ServerName, language = Config.Language }));
        PairController.Map(app, this);
        var authed = SessionController.MapAuthed(app, this);
        TransfersController.Map(authed, this);
        app.Map("/ws", Hub.HandleAsync);
        // Unencrypted laptop→phone files via Safari's download manager (random link, phone's address only).
        app.MapGet("/dl/{ticket}", async (string ticket, HttpContext ctx) =>
        {
            if (Transfers.ResolveTicket(ticket, RequestGuards.ClientIp(ctx)) is not { } t)
                return Results.Json(new { error = "This download link is not valid." }, statusCode: 404);
            await Transfers.HandleDownloadAsync(ctx, t.Id, t.DeviceId, direct: true);
            return Results.Empty;
        }).RequireRateLimiting("ticket");
        WebAppController.Map(app, this);
        app.MapFallback((HttpContext ctx) => Results.Json(new { error = "Not found" }, statusCode: 404));
        return app;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync("AirBridge is closing");
        Hub.Dispose();
    }
}

using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AirBridge.Server.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AirBridge.Server.Services;

/// <summary>
/// Live status channel to phones over WebSockets (file bytes never go through here).
/// Paired phones: the first message is {"type":"open","sid","nonce","sig"} for an existing secure
/// connection; after that every message in both directions is an encrypted, numbered envelope
/// {"v":2,"k":counter,"n":nonce,"c":ciphertext} – so file names and sizes in status updates are
/// never visible on the network, and replayed or reordered messages are rejected.
/// Phones that are still pairing send {"type":"pair","id","secret"} and receive only
/// {"type":"pairing:changed"} hints (no secrets).
/// </summary>
public sealed class DeviceHub : IDisposable
{
    sealed class Conn(WebSocket ws, string? deviceId, SecureSession? session)
    {
        public WebSocket Ws { get; } = ws;
        public string? DeviceId { get; } = deviceId;
        public SecureSession? Session { get; } = session;
        public SemaphoreSlim SendLock { get; } = new(1, 1);
    }

    readonly ConcurrentDictionary<Conn, byte> _conns = new();
    readonly ConcurrentDictionary<string, byte> _pending = new();
    readonly ConcurrentDictionary<Conn, byte> _notifying = new();
    readonly PairingManager _pairing;
    readonly ChannelManager _channels;
    readonly Func<string, DeviceSnapshot?> _snapshot;
    readonly ILogger _log;
    readonly Timer _flush;
    readonly Timer _ping;

    public event Action? ConnectionsChanged;

    public DeviceHub(PairingManager pairing, ChannelManager channels, Func<string, DeviceSnapshot?> snapshot, ILogger log)
    {
        _pairing = pairing;
        _channels = channels;
        _snapshot = snapshot;
        _log = log;
        _flush = new Timer(_ => _ = FlushAsync(), null, 150, 150);
        _ping = new Timer(_ => _ = BroadcastAsync(c => true, new { type = "ping" }), null, 10_000, 10_000);
        _pairing.Changed += () => _ = BroadcastAsync(c => c.DeviceId is null, new { type = "pairing:changed" });
        _channels.Closed += s =>
        {
            foreach (var c in _conns.Keys.Where(c => c.Session == s && !_notifying.ContainsKey(c)).ToList())
                _ = CloseAsync(c, WebSocketCloseStatus.PolicyViolation, "connection ended");
        };
    }

    public bool IsConnected(string deviceId) => _conns.Keys.Any(c => c.DeviceId == deviceId && c.Ws.State == WebSocketState.Open);

    /// <summary>Coalesces updates: at most ~6 pushes per second per device.</summary>
    public void QueueState(string? deviceId)
    {
        if (deviceId is null) foreach (var c in _conns.Keys) { if (c.DeviceId is not null) _pending[c.DeviceId] = 0; }
        else _pending[deviceId] = 0;
    }

    /// <summary>Tells a phone it can start (the laptop user approved this connection).</summary>
    /// <summary>Tells the phone its connection was allowed, then sends it the current state.</summary>
    public void NotifyApproved(SecureSession s)
    {
        _ = BroadcastAsync(c => c.Session == s, new { type = "connection:approved" });
        QueueState(s.DeviceId);
    }

    async Task FlushAsync()
    {
        foreach (var id in _pending.Keys.ToList())
        {
            if (!_pending.TryRemove(id, out _)) continue;
            var snap = _snapshot(id);
            if (snap is not null) await BroadcastAsync(c => c.DeviceId == id && c.Session is { Approved: true }, new { type = "state", data = snap });
        }
    }

    /// <summary>
    /// Sends "session:revoked" to the device's phones. Messages are sealed synchronously, so this
    /// must run before the connection keys are wiped.
    /// </summary>
    public void NotifyRevoked(string deviceId)
    {
        foreach (var c in _conns.Keys.Where(c => c.DeviceId == deviceId).ToList())
        {
            var bytes = Encode(c, new { type = "session:revoked" });
            _notifying[c] = 0; // the notice goes out before the socket is closed
            _ = Task.Run(async () =>
            {
                try
                {
                    if (bytes is not null) await SendBytesAsync(c, bytes);
                    await CloseAsync(c, WebSocketCloseStatus.PolicyViolation, "revoked");
                }
                finally { _notifying.TryRemove(c, out _); }
            });
        }
    }

    /// <summary>Drops every socket (sharing stopped). Clients reconnect automatically once it restarts.</summary>
    public async Task CloseAllAsync()
    {
        foreach (var c in _conns.Keys.ToList()) await CloseAsync(c, WebSocketCloseStatus.EndpointUnavailable, "server stopping");
    }

    async Task CloseAsync(Conn c, WebSocketCloseStatus status, string reason)
    {
        try
        {
            using var cts = new CancellationTokenSource(2000);
            if (c.Ws.State == WebSocketState.Open) await c.Ws.CloseOutputAsync(status, reason, cts.Token);
            // Let the client's close frame arrive; abort only if it never answers.
            _ = Task.Delay(3000).ContinueWith(_ => c.Ws.Abort());
            return;
        }
        catch { }
        c.Ws.Abort();
    }

    Task BroadcastAsync(Func<Conn, bool> filter, object message) =>
        Task.WhenAll(_conns.Keys.Where(filter).ToList().Select(c => Encode(c, message) is { } b ? SendBytesAsync(c, b) : Task.CompletedTask));

    /// <summary>Serialises (and for paired phones encrypts) a message; null if the connection's keys are gone.</summary>
    static byte[]? Encode(Conn c, object message)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(message, Json.Options);
        if (c.Session is not { } s) return json;
        if (s.Closed) return null;
        var counter = s.NextOutgoingCounter();
        var nonce = E2E.RandomBytes(E2E.NonceSize);
        var sealedMsg = E2E.Seal(s.LaptopToPhone, nonce, json, E2E.WsAd(true, s.Sid, counter));
        return JsonSerializer.SerializeToUtf8Bytes(new { v = 2, k = counter, n = E2E.B64(nonce), c = E2E.B64(sealedMsg) });
    }

    async Task SendBytesAsync(Conn c, byte[] bytes)
    {
        if (c.Ws.State != WebSocketState.Open) return;
        await c.SendLock.WaitAsync();
        try
        {
            using var cts = new CancellationTokenSource(10_000);
            await c.Ws.SendAsync(bytes, WebSocketMessageType.Text, true, cts.Token);
        }
        catch { c.Ws.Abort(); }
        finally { c.SendLock.Release(); }
    }

    /// <summary>Decrypts a phone→laptop envelope; null if it is not authentic or out of order.</summary>
    static JsonDocument? Decode(SecureSession s, string text)
    {
        try
        {
            using var env = JsonDocument.Parse(text);
            var r = env.RootElement;
            if (!r.TryGetProperty("k", out var k) || !k.TryGetInt64(out var counter)) return null;
            var nonce = E2E.FromB64(r.TryGetProperty("n", out var n) ? n.GetString() : null, E2E.NonceSize);
            var ct = E2E.FromB64(r.TryGetProperty("c", out var c) ? c.GetString() : null);
            if (nonce is null || ct is null || s.Closed) return null;
            var plain = E2E.Open(s.PhoneToLaptop, nonce, ct, E2E.WsAd(false, s.Sid, counter));
            if (plain is null || !s.AcceptIncomingCounter(counter)) return null;
            return JsonDocument.Parse(plain);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; }
    }

    public async Task HandleAsync(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = 400;
            return;
        }
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        var ip = RequestGuards.ClientIp(ctx);

        // First frame must authenticate within 10 s.
        using var authCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        authCts.CancelAfter(10_000);
        var first = await ReceiveTextAsync(ws, authCts.Token);
        SecureSession? session = null;
        try
        {
            using var doc = JsonDocument.Parse(first ?? "{}");
            var root = doc.RootElement;
            string? Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var type = Str("type");
            if (type == "open")
            {
                var s = _channels.Get(Str("sid"));
                var nonce = Str("nonce");
                var ok = s is { Closed: false } && s.Ip == ip && E2E.FromB64(nonce, 16) is not null
                         && Crypto.SafeEquals(Str("sig"), E2E.B64(E2E.Hmac(s.AuthKey, E2E.Utf8("AB-ws-v2\n" + nonce))))
                         && s.RememberNonce("ws:" + nonce);
                if (!ok)
                {
                    // Plain notice (no keys involved): the phone opens a new secure connection.
                    await ws.SendAsync("{\"type\":\"session:closed\"}"u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
                    await ws.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "unauthorized", CancellationToken.None);
                    return;
                }
                session = s;
            }
            else if (!(type == "pair" && _pairing.VerifySecret(Str("id") ?? "", Str("secret"))))
            {
                await ws.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "unauthorized", CancellationToken.None);
                return;
            }
        }
        catch (JsonException)
        {
            ws.Abort();
            return;
        }

        var conn = new Conn(ws, session?.DeviceId, session);
        _conns[conn] = 0;
        ConnectionsChanged?.Invoke();
        try
        {
            if (session is not null)
            {
                if (!session.Approved && Encode(conn, new { type = "connection:pending" }) is { } pending) await SendBytesAsync(conn, pending);
                else if (_snapshot(session.DeviceId) is { } snap && Encode(conn, new { type = "state", data = snap }) is { } b) await SendBytesAsync(conn, b);
            }
            // Drain incoming frames (encrypted pongs) until the client goes away.
            while (ws.State == WebSocketState.Open && await ReceiveTextAsync(ws, ctx.RequestAborted) is { } text)
            {
                if (session is null) continue;
                using var msg = Decode(session, text);
                if (msg is null)
                {
                    _log.LogWarning("Rejected an unauthentic WebSocket message");
                    await CloseAsync(conn, WebSocketCloseStatus.PolicyViolation, "unauthentic message");
                    break;
                }
                session.LastUsed = Clock.Now();
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
        finally
        {
            _conns.TryRemove(conn, out _);
            ConnectionsChanged?.Invoke();
            if (ws.State == WebSocketState.Open) ws.Abort();
        }
    }

    static async Task<string?> ReceiveTextAsync(WebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult r;
            try { r = await ws.ReceiveAsync(buffer, ct); }
            catch { return null; }
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, r.Count);
            if (ms.Length > 16 * 1024) return null; // control channel only – tiny messages
            if (r.EndOfMessage) return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    public void Dispose()
    {
        _flush.Dispose();
        _ping.Dispose();
    }
}

using System.Security.Cryptography;
using System.Text.Json;
using AirBridge.Server.Security;
using AirBridge.Server.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using static AirBridge.Server.Controllers.ApiHelpers;

namespace AirBridge.Server.Controllers;

/// <summary>
/// Secure connections (protocol v2).
/// <list type="bullet">
/// <item><c>POST /api/session/open</c>: X25519 exchange authenticated with the device credential → connection keys.</item>
/// <item>Every other /api route: headers X-AB-Sid, X-AB-Nonce, X-AB-Sig (HMAC over method, path, nonce and
/// body hash). Nonces are single-use (no replay), the connection is bound to the phone's address, JSON
/// request bodies are decrypted here and JSON responses are encrypted (file names, sizes and states
/// never travel in the clear). Cookies are not used at all; state-changing requests cannot be forged
/// cross-site because they need the signature.</item>
/// </list>
/// </summary>
public static class SessionController
{
    sealed record OpenBody(string? DeviceId, string? Pk, string? Nonce, string? Mac);
    sealed record PrefsBody(bool? Encrypt);
    sealed record Envelope(int V, string? N, string? C);

    static readonly Dictionary<OpenFailure, (int Status, string Text, string Reason)> OpenFailures = new()
    {
        [OpenFailure.UnknownDevice] = (401, "This phone is no longer paired with the laptop. Pair again.", "not-paired"),
        [OpenFailure.BadMac] = (401, "This phone is no longer paired with the laptop. Pair again.", "not-paired"),
        [OpenFailure.BadRequest] = (400, "Invalid connection request.", "bad-request"),
        [OpenFailure.Expired] = (401, "The pairing with this phone has expired. Pair again.", "expired"),
        [OpenFailure.IpChanged] = (401, "This phone's network address changed since it was paired. For your safety, pair again.", "address-changed"),
    };

    public static RouteGroupBuilder MapAuthed(IEndpointRouteBuilder app, AirBridgeServer server)
    {
        app.MapPost("/api/session/open", async (HttpContext ctx) =>
        {
            var b = await ReadJsonAsync<OpenBody>(ctx);
            if (b?.DeviceId is not { Length: > 0 and <= 64 } deviceId) return Error(400, "Invalid connection request.");
            var (reply, failure) = server.Channels.Open(deviceId, RequestGuards.ClientIp(ctx), b.Pk, b.Nonce, b.Mac);
            if (failure is { } f)
            {
                var e = OpenFailures[f];
                return Error(e.Status, e.Text, new { reason = e.Reason });
            }
            return Results.Json(reply, Json.Options);
        }).RequireRateLimiting("open");

        var g = app.MapGroup("/api");
        g.AddEndpointFilter(async (ic, next) =>
        {
            var ctx = ic.HttpContext;
            var req = ctx.Request;
            var s = server.Channels.Get(req.Headers["X-AB-Sid"].ToString());
            if (s is null || s.Closed) return Error(401, "Secure connection expired.", new { reason = "no-session" });
            if (s.Ip != RequestGuards.ClientIp(ctx)) return Error(401, "Secure connection used from another address.", new { reason = "no-session" });
            var nonce = req.Headers["X-AB-Nonce"].ToString();
            if (E2E.FromB64(nonce, 16) is null) return Error(400, "Missing request nonce.");

            var streaming = ctx.GetEndpoint()?.Metadata.GetMetadata<StreamingEndpoint>() is not null;
            byte[] body = [];
            if (!streaming)
            {
                if (req.ContentLength is > MaxJsonBody * 2) return Error(413, "Request too large.");
                using var ms = new MemoryStream();
                var buffer = new byte[16 * 1024];
                int n;
                while ((n = await req.Body.ReadAsync(buffer, ctx.RequestAborted)) > 0)
                {
                    ms.Write(buffer, 0, n);
                    if (ms.Length > MaxJsonBody * 2) return Error(413, "Request too large.");
                }
                body = ms.ToArray();
            }
            var bodyHash = streaming ? "-" : Convert.ToHexStringLower(SHA256.HashData(body));
            var expected = E2E.RequestSignature(s.AuthKey, req.Method, req.Path.Value + req.QueryString.Value, nonce, bodyHash);
            if (!Crypto.SafeEquals(expected, req.Headers["X-AB-Sig"].ToString()))
                return Error(401, "Request signature invalid.", new { reason = "bad-signature" });
            if (!s.RememberNonce(nonce)) return Error(401, "Request replayed.", new { reason = "replay" });
            if (!s.Approved) return Error(403, "Waiting for approval on the laptop.", new { reason = "awaiting-approval" });
            var device = server.Sessions.Get(s.DeviceId);
            if (device is null) return Error(401, "This phone is no longer paired with the laptop. Pair again.", new { reason = "not-paired" });

            s.LastUsed = Clock.Now();
            ctx.Items["device"] = device;
            ctx.Items["chan"] = s;
            if (body.Length > 0)
            {
                Envelope? env;
                try { env = JsonSerializer.Deserialize<Envelope>(body, Json.Options); }
                catch (JsonException) { env = null; }
                var n12 = E2E.FromB64(env?.N, E2E.NonceSize);
                var ct = E2E.FromB64(env?.C);
                var plain = env?.V == 2 && n12 is not null && ct is not null ? E2E.Open(s.PhoneToLaptop, n12, ct, E2E.RpcAd(true, s.Sid, nonce)) : null;
                if (plain is null) return Error(400, "Request could not be decrypted.", new { reason = "bad-envelope" });
                ctx.Items["json"] = plain;
            }
            else if (!streaming) ctx.Items["json"] = null;

            var result = await next(ic);
            return !streaming && result is IResult r ? new SealedResult(r, s, nonce) : result;
        });

        g.MapGet("/session", (HttpContext ctx) =>
        {
            var d = Device(ctx);
            return Results.Json(new
            {
                device = new { d.Id, d.Name, d.ExpiresAt, d.PairedAt },
                desktopName = server.Config.DeviceName,
                requireEncryption = server.Config.RequireEncryption,
            }, Json.Options);
        });
        g.MapPost("/session/prefs", async (HttpContext ctx) =>
        {
            var body = await ReadJsonAsync<PrefsBody>(ctx);
            if (body?.Encrypt is { } e) Channel(ctx).PrefersEncryption = e;
            return Results.Json(new { ok = true, requireEncryption = server.Config.RequireEncryption });
        });
        g.MapPost("/session/close", (HttpContext ctx) =>
        {
            server.Channels.Close(Channel(ctx).Sid);
            return Results.Json(new { ok = true });
        });
        g.MapPost("/session/logout", (HttpContext ctx) =>
        {
            server.Sessions.Revoke(Device(ctx).Id);
            return Results.Json(new { ok = true });
        });
        return g;
    }

    /// <summary>Runs the inner result into a buffer and sends it as an encrypted envelope bound to the request.</summary>
    sealed class SealedResult(IResult inner, SecureSession s, string requestNonce) : IResult
    {
        public async Task ExecuteAsync(HttpContext ctx)
        {
            var original = ctx.Response.Body;
            using var ms = new MemoryStream();
            ctx.Response.Body = ms;
            try { await inner.ExecuteAsync(ctx); }
            finally { ctx.Response.Body = original; }
            if (s.Closed) { ctx.Response.StatusCode = 401; return; }
            var nonce = E2E.RandomBytes(E2E.NonceSize);
            var sealedBody = E2E.Seal(s.LaptopToPhone, nonce, ms.ToArray(), E2E.RpcAd(false, s.Sid, requestNonce));
            ctx.Response.ContentLength = null;
            ctx.Response.ContentType = "application/json";
            ctx.Response.Headers["X-AB-Sealed"] = "2";
            await ctx.Response.WriteAsJsonAsync(new { v = 2, n = E2E.B64(nonce), c = E2E.B64(sealedBody) });
        }
    }
}

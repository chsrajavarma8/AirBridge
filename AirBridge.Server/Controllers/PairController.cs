using AirBridge.Server.Security;
using AirBridge.Server.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using static AirBridge.Server.Controllers.ApiHelpers;

namespace AirBridge.Server.Controllers;

/// <summary>Pairing (protocol v2): request → reveal → confirm on both devices. See <see cref="PairingManager"/>.</summary>
public static class PairController
{
    sealed record PairRequestBody(string? DeviceName, string? Pk);
    sealed record RevealBody(string? Nonce);
    sealed record ConfirmBody(string? Code);

    static readonly Dictionary<ConfirmFailure, (int Status, string Text, string Reason)> Failures = new()
    {
        [ConfirmFailure.NotFound] = (404, "Pairing request not found.", "not-found"),
        [ConfirmFailure.Expired] = (410, "This pairing code has expired. Start pairing again.", "expired"),
        [ConfirmFailure.WrongCode] = (403, "Incorrect pairing code.", "wrong-code"),
        [ConfirmFailure.NotPending] = (409, "This pairing request is no longer active.", "not-pending"),
        [ConfirmFailure.Locked] = (423, "Too many incorrect attempts. Start pairing again.", "locked"),
    };

    public static void Map(IEndpointRouteBuilder app, AirBridgeServer server)
    {
        var pairing = server.Pairing;
        var g = app.MapGroup("/api/pair");
        static string Secret(HttpContext c) => c.Request.Headers["X-Pairing-Secret"].ToString();

        g.MapPost("/request", async (HttpContext ctx) =>
        {
            if (!server.Config.PairingEnabled)
                return Error(403, "Pairing new devices is turned off on the laptop. Turn it on in AirBridge and try again.", new { reason = "pairing-disabled" });
            var body = await ReadJsonAsync<PairRequestBody>(ctx);
            var name = body?.DeviceName?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 60 || name.Any(char.IsControl)) return Error(400, "Enter a device name (1–60 characters).");
            if (E2E.FromB64(body!.Pk, 32) is not { } pk) return Error(400, "Missing or invalid public key.", new { reason = "bad-key" });
            var ticket = pairing.Create(name, FileNames.DescribeUserAgent(ctx.Request.Headers.UserAgent), RequestGuards.ClientIp(ctx), pk);
            return ticket is null
                ? Error(429, "Too many devices are pairing right now. Try again in a minute.")
                : Results.Json(ticket, Json.Options, statusCode: 201);
        }).RequireRateLimiting("pair");

        g.MapPost("/{id}/reveal", async (string id, HttpContext ctx) =>
        {
            var body = await ReadJsonAsync<RevealBody>(ctx);
            var (n, failure) = pairing.Reveal(id, Secret(ctx), E2E.FromB64(body?.Nonce, 32));
            return failure switch
            {
                null => Results.Json(new { nonce = n }, Json.Options),
                RevealFailure.NotFound => Error(404, "Pairing request not found."),
                RevealFailure.BadRequest => Error(400, "Invalid pairing data."),
                _ => Error(409, "This pairing request is no longer active.", new { reason = "not-pending" }),
            };
        }).RequireRateLimiting("confirm");

        g.MapGet("/{id}/status", (string id, HttpContext ctx) =>
        {
            if (!pairing.VerifySecret(id, Secret(ctx))) return Error(404, "Pairing request not found.");
            var info = pairing.Get(id)!;
            var o = new Dictionary<string, object?>
            {
                ["id"] = info.Id, ["deviceName"] = info.DeviceName, ["expiresAt"] = info.ExpiresAt,
                ["desktopConfirmed"] = info.DesktopConfirmed, ["deviceConfirmed"] = info.DeviceConfirmed,
                ["status"] = info.Status, ["restart"] = info.Restart,
            };
            if (info.Status == PairingStatus.Paired && pairing.TakeDevice(id) is { } deviceId) o["deviceId"] = deviceId;
            return Results.Json(o, Json.Options);
        });

        g.MapPost("/{id}/confirm", async (string id, HttpContext ctx) =>
        {
            var body = await ReadJsonAsync<ConfirmBody>(ctx);
            if (body?.Code is not { Length: 6 } code || !code.All(char.IsAsciiDigit)) return Error(400, "The code must be six digits.");
            var r = pairing.ConfirmDevice(id, Secret(ctx), code);
            if (!r.Ok)
            {
                var f = Failures[r.Failure!.Value];
                return Error(f.Status, f.Text, new { reason = f.Reason });
            }
            return Results.Json(new { status = r.Request!.Status, desktopConfirmed = r.Request.DesktopConfirmed, deviceConfirmed = r.Request.DeviceConfirmed }, Json.Options);
        }).RequireRateLimiting("confirm");

        g.MapPost("/{id}/cancel", (string id, HttpContext ctx) =>
        {
            if (!pairing.VerifySecret(id, Secret(ctx))) return Error(404, "Pairing request not found.");
            pairing.Cancel(id);
            return Results.Json(new { ok = true });
        });
    }
}

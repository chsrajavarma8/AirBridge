using AirBridge.Server.Security;
using AirBridge.Server.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using static AirBridge.Server.Controllers.ApiHelpers;

namespace AirBridge.Server.Controllers;

public static class TransfersController
{
    sealed record OfferBody(List<OfferFile>? Files);
    sealed record VerifyBody(string? Sha256);

    const long MaxFileSize = 1L << 50;

    public static void Map(RouteGroupBuilder authed, AirBridgeServer server)
    {
        var transfers = server.Transfers;
        var g = authed.MapGroup("/transfers");

        g.MapGet("/", (HttpContext ctx) => Results.Json(new { transfers = transfers.ListForDevice(Device(ctx).Id) }, Json.Options));

        g.MapPost("/offer", async (HttpContext ctx) =>
        {
            var body = await ReadJsonAsync<OfferBody>(ctx);
            var files = body?.Files;
            if (files is null || files.Count is < 1 or > 1000 || files.Any(f =>
                    f is null || string.IsNullOrEmpty(f.ClientId) || f.ClientId.Length > 64 ||
                    string.IsNullOrEmpty(f.Name) || f.Name.Length > 1024 ||
                    f.Size is < 0 or > MaxFileSize || (f.Type?.Length ?? 0) > 200 || (f.RelativePath?.Length ?? 0) > 2048))
                return Error(400, "Invalid file list.");
            if (server.Config.RequireEncryption && files.Any(f => !f.Encrypted))
                return Error(403, "The laptop requires encrypted transfers. Turn Encrypt on and send again.", new { reason = "encryption-required" });
            var created = transfers.OfferFromDevice(Device(ctx), files);
            return Results.Json(new
            {
                transfers = created.Select((t, i) => new Dictionary<string, object?>
                {
                    ["id"] = t.Id, ["clientId"] = files[i].ClientId, ["name"] = t.Name, ["status"] = t.Status,
                }),
            }, Json.Options, statusCode: 201);
        });

        g.MapGet("/{id}", (string id, HttpContext ctx) =>
        {
            var d = Device(ctx).Id;
            var t = transfers.ListForDevice(d).FirstOrDefault(x => x.Id == id);
            if (t is null) return Error(404, "Transfer not found");
            var received = t.Direction == TransferDirection.ToDesktop ? transfers.ReceivedBytes(id, d) : 0;
            return Results.Json(new { transfer = t, receivedBytes = received }, Json.Options);
        });

        g.MapPost("/{id}/upload", async (string id, HttpContext ctx) =>
        {
            var q = ctx.Request.Query;
            if (q.ContainsKey("chunk"))
            {
                if (!long.TryParse(q["chunk"].ToString(), out var chunk) || chunk < 0) return Error(400, "Invalid chunk");
                if (E2E.FromB64(ctx.Request.Headers["X-AB-File-Salt"].ToString(), 32) is not { } salt) return Error(400, "Missing file salt");
                await transfers.HandleEncryptedUploadAsync(ctx, id, Device(ctx).Id, chunk, Channel(ctx).PhoneToLaptop, salt);
                return Results.Empty;
            }
            if (!long.TryParse(q["offset"].ToString() is { Length: > 0 } s ? s : "0", out var offset) || offset < 0)
                return Error(400, "Invalid offset");
            await transfers.HandleUploadAsync(ctx, id, Device(ctx).Id, offset);
            return Results.Empty;
        }).WithMetadata(new StreamingEndpoint());

        g.MapPost("/{id}/verify", async (string id, HttpContext ctx) =>
        {
            var body = await ReadJsonAsync<VerifyBody>(ctx);
            if (body is null || (body.Sha256?.Length ?? 0) > 128) return Error(400, "Invalid hash");
            var d = Device(ctx).Id;
            var t = transfers.Get(id);
            if (t is null || t.DeviceId != d) return Error(404, "Transfer not found");
            var info = t.Direction == TransferDirection.ToDesktop
                ? await transfers.VerifyIncomingAsync(id, d, body.Sha256)
                : transfers.VerifyOutgoing(id, d, body.Sha256);
            return Results.Json(new { transfer = info }, Json.Options);
        });

        g.MapPost("/{id}/accept", (string id, HttpContext ctx) =>
            Results.Json(new { transfer = transfers.AcceptOutgoing(id, Device(ctx).Id) }, Json.Options));
        g.MapPost("/{id}/reject", (string id, HttpContext ctx) =>
            Results.Json(new { transfer = transfers.RejectOutgoing(id, Device(ctx).Id) }, Json.Options));
        g.MapPost("/{id}/cancel", (string id, HttpContext ctx) =>
        {
            transfers.CancelForDevice(id, Device(ctx).Id);
            return Results.Json(new { transfer = transfers.Get(id) }, Json.Options);
        });

        g.MapGet("/{id}/download", async (string id, HttpContext ctx) =>
        {
            var q = ctx.Request.Query;
            if (q["mode"] == "enc")
            {
                if (!long.TryParse(q["chunk"].ToString() is { Length: > 0 } c ? c : "0", out var chunk)) return Error(400, "Invalid chunk");
                await transfers.HandleEncryptedDownloadAsync(ctx, id, Device(ctx).Id, chunk, Channel(ctx).LaptopToPhone);
            }
            else await transfers.HandleDownloadAsync(ctx, id, Device(ctx).Id, direct: false);
            return Results.Empty;
        }).WithMetadata(new StreamingEndpoint());

        // Unencrypted files only: a link Safari's download manager can fetch (it cannot sign requests).
        g.MapPost("/{id}/ticket", (string id, HttpContext ctx) =>
        {
            var d = Device(ctx).Id;
            if (transfers.Get(id) is { Status: TransferStatus.Waiting, DeviceId: var owner } && owner == d) transfers.AcceptOutgoing(id, d);
            var ticket = transfers.CreateDirectTicket(id, d, RequestGuards.ClientIp(ctx));
            return Results.Json(new { url = $"/dl/{ticket}" }, Json.Options);
        });
    }
}

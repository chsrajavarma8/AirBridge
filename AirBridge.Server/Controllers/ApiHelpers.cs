using System.Text.Json;
using AirBridge.Server.Security;
using Microsoft.AspNetCore.Http;

namespace AirBridge.Server.Controllers;

/// <summary>Marks routes whose bodies are streamed (file data): they are not buffered or wrapped in envelopes.</summary>
public sealed class StreamingEndpoint;

static class ApiHelpers
{
    public const int MaxJsonBody = 256 * 1024;

    public static IResult Error(int status, string message, object? extra = null)
    {
        var body = new Dictionary<string, object?> { ["error"] = message };
        if (extra is not null)
            foreach (var p in extra.GetType().GetProperties()) body[p.Name] = p.GetValue(extra);
        return Results.Json(body, Json.Options, statusCode: status);
    }

    /// <summary>
    /// Reads and size-limits a JSON body; returns null for malformed input. On secure routes the
    /// body was already authenticated and decrypted by the session filter.
    /// </summary>
    public static async Task<T?> ReadJsonAsync<T>(HttpContext ctx) where T : class
    {
        try
        {
            if (ctx.Items.TryGetValue("json", out var decrypted))
                return decrypted is byte[] b ? JsonSerializer.Deserialize<T>(b, Json.Options) : null;
            if (ctx.Request.ContentLength is > MaxJsonBody) return null;
            return await JsonSerializer.DeserializeAsync<T>(ctx.Request.Body, Json.Options, ctx.RequestAborted);
        }
        catch (JsonException) { return null; }
    }

    public static SessionRecord Device(HttpContext ctx) => (SessionRecord)ctx.Items["device"]!;

    public static SecureSession Channel(HttpContext ctx) => (SecureSession)ctx.Items["chan"]!;
}

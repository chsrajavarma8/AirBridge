using System.Net;
using Microsoft.AspNetCore.Http;
using AirBridge.Server.Networking;

namespace AirBridge.Server.Security;

/// <summary>LAN-only source check, Host/Origin validation (anti DNS-rebinding, no CORS) and security headers.</summary>
public static class RequestGuards
{
    public static bool IsLanClient(HttpContext ctx) => LanAddress.IsLan(ctx.Connection.RemoteIpAddress);

    public static string ClientIp(HttpContext ctx) =>
        ctx.Connection.RemoteIpAddress is { } ip ? LanAddress.Normalize(ip).ToString() : "";

    public static string? CheckHostAndOrigin(HttpRequest req, IReadOnlySet<string> allowedHosts)
    {
        var host = req.Host.Value?.ToLowerInvariant() ?? "";
        if (!allowedHosts.Contains(host)) return "Unknown host";
        var origin = req.Headers.Origin.ToString();
        if (origin == "null") return "Opaque origins are not allowed";
        var scheme = req.IsHttps ? "https" : "http";
        if (origin.Length > 0 && !string.Equals(origin, $"{scheme}://{host}", StringComparison.OrdinalIgnoreCase))
            return "Cross-origin requests are not allowed";
        var site = req.Headers["Sec-Fetch-Site"].ToString();
        if (site.Length > 0 && site is not ("same-origin" or "none")) return "Cross-site requests are not allowed";
        return null;
    }

    public static void AddSecurityHeaders(HttpResponse res)
    {
        var h = res.Headers;
        h["X-Content-Type-Options"] = "nosniff";
        h["X-Frame-Options"] = "DENY";
        h["Referrer-Policy"] = "no-referrer";
        h["Cross-Origin-Resource-Policy"] = "same-origin";
        h["Cross-Origin-Opener-Policy"] = "same-origin";
        h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=(), bluetooth=(), serial=(), interest-cohort=()";
        h["X-Permitted-Cross-Domain-Policies"] = "none";
        h["Content-Security-Policy"] =
            "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; " +
            "connect-src 'self' ws: wss:; worker-src 'self' blob:; object-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    }
}

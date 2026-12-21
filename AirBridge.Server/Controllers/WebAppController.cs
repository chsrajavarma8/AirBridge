using AirBridge.Server.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.FileProviders;

namespace AirBridge.Server.Controllers;

/// <summary>Serves only the phone web app and the legal pages – never any other file.</summary>
public static class WebAppController
{
    static readonly string[] PublicFiles = ["manifest.webmanifest", "icon-192.png", "icon-512.png", "apple-touch-icon.png", "favicon.png"];
    static readonly string[] LegalDocs = ["about", "privacy", "terms", "cookies", "licenses"];

    public static void Map(WebApplication app, AirBridgeServer server)
    {
        var root = server.Config.WebRoot;
        app.MapGet("/", async (HttpContext ctx) =>
        {
            var index = Path.Combine(root, "index.html");
            if (!File.Exists(index)) return Results.Problem("The phone web app is not installed.", statusCode: 500);
            ctx.Response.Headers.CacheControl = "no-cache";
            return Results.File(index, "text/html; charset=utf-8");
        });
        foreach (var f in PublicFiles)
        {
            var file = f;
            app.MapGet("/" + file, () =>
            {
                var p = Path.Combine(root, file);
                return File.Exists(p) ? Results.File(p, file.EndsWith(".png") ? "image/png" : "application/manifest+json") : Results.NotFound();
            });
        }
        foreach (var d in LegalDocs)
        {
            var doc = d;
            app.MapGet($"/legal/{doc}.md", () =>
            {
                var p = Path.Combine(server.Config.LegalRoot, doc + ".md");
                return File.Exists(p) ? Results.File(p, "text/markdown; charset=utf-8") : Results.NotFound();
            });
        }
        var assets = Path.Combine(root, "assets");
        if (Directory.Exists(assets))
        {
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new PhysicalFileProvider(assets),
                RequestPath = "/assets",
                ServeUnknownFileTypes = false,
                OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "public, max-age=2592000, immutable",
            });
        }
    }
}

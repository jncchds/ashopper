using Microsoft.AspNetCore.ResponseCompression;

namespace Ashopper.Api.Http;

/// <summary>
/// Serves the built UI from wwwroot, for the all-in-one image. Same caching and security headers as
/// frontend/nginx, which does this job when UI and API are separate containers (then there is no wwwroot).
/// </summary>
public static class SpaHosting
{
    private const string ContentSecurityPolicy =
        "default-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";

    public static IServiceCollection AddSpaHosting(this IServiceCollection services) => services.AddResponseCompression(o =>
        o.MimeTypes = ["text/html", "text/css", "text/javascript", "application/javascript", "application/json", "image/svg+xml"]);

    public static bool HasSpa(this WebApplication app) => app.Environment.WebRootFileProvider.GetFileInfo("index.html").Exists;

    /// <summary>Call before the rate limiter and authentication: static files need neither.</summary>
    public static void UseSpaFiles(this WebApplication app)
    {
        app.Use((http, next) =>
        {
            var headers = http.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
            headers.ContentSecurityPolicy = ContentSecurityPolicy;
            return next(http);
        });
        app.UseResponseCompression();
        app.UseDefaultFiles();
        app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = c => SetCaching(c.Context) });
    }

    /// <summary>Client-side routes get index.html; unknown API paths and missing assets stay 404.</summary>
    public static void MapSpaFallback(this WebApplication app)
    {
        foreach (var prefix in new[] { "api", "auth", "assets" })
            app.MapFallback($"/{prefix}/{{**rest}}", () => Results.NotFound()).ExcludeFromDescription();
        app.MapFallbackToFile("index.html", new StaticFileOptions { OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache" });
    }

    /// <summary>Vite puts a content hash in the names under /assets; everything else must be revalidated.</summary>
    private static void SetCaching(HttpContext http) =>
        http.Response.Headers.CacheControl = http.Request.Path.StartsWithSegments("/assets") ? "public, max-age=31536000, immutable" : "no-cache";
}

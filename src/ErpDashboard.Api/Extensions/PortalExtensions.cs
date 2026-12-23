using System.Text.RegularExpressions;

namespace ErpDashboard.Api.Extensions;

/// Serves the portal from wwwroot with the same rules as deploy/nginx/nginx.conf; keep the two in step.
public static partial class PortalExtensions
{
    private const string ContentPolicy =
        "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; "
        + "connect-src 'self'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";

    public static void UsePortal(this WebApplication app) =>
        app.MapWhen(
            context => !context.Request.Path.StartsWithSegments("/api")
                       && !context.Request.Path.StartsWithSegments("/health"),
            portal =>
            {
                portal.Use((context, next) =>
                {
                    // A page address gets index.html; a missing file stays a 404.
                    if (!Path.HasExtension(context.Request.Path.Value))
                        context.Request.Path = "/index.html";
                    return next(context);
                });
                portal.UseStaticFiles(new StaticFileOptions
                {
                    OnPrepareResponse = file =>
                    {
                        var headers = file.Context.Response.Headers;
                        headers.ContentSecurityPolicy = ContentPolicy;
                        headers.CacheControl = HashedFile().IsMatch(file.File.Name)
                            ? "public, max-age=31536000, immutable"
                            : "no-cache";
                    }
                });
            });

    [GeneratedRegex(@"-[A-Za-z0-9_-]{8}\.(js|css)$")]
    private static partial Regex HashedFile();
}

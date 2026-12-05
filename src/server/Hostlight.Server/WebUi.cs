using Microsoft.Net.Http.Headers;

namespace Hostlight.Server;

/// <summary>
/// Serves the compiled React app (src/web, copied to wwwroot at image build time).
/// Hashed assets are cached for a year; index.html is never cached so upgrades
/// take effect on the next load. Unknown /api paths stay 404 instead of
/// returning the app.
/// </summary>
internal static class WebUi
{
    public static WebApplication UseWebUi(this WebApplication app)
    {
        var root = app.Environment.WebRootFileProvider;
        if (!root.GetFileInfo("index.html").Exists)
        {
            app.Logger.LogInformation("No web UI found in {WebRoot}; serving the API only", app.Environment.WebRootPath ?? "(none)");
            return app;
        }
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = ctx =>
            {
                var path = ctx.Context.Request.Path;
                ctx.Context.Response.Headers[HeaderNames.CacheControl] = path.StartsWithSegments("/assets")
                    ? "public, max-age=31536000, immutable"
                    : "no-cache";
            },
        });
        app.MapFallback(async ctx =>
        {
            var path = ctx.Request.Path;
            if (!HttpMethods.IsGet(ctx.Request.Method) || path.StartsWithSegments("/api") || path.StartsWithSegments("/v1")
                || Path.HasExtension(path.Value))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers[HeaderNames.CacheControl] = "no-cache";
            await ctx.Response.SendFileAsync(root.GetFileInfo("index.html"), ctx.RequestAborted).ConfigureAwait(false);
        });
        return app;
    }
}

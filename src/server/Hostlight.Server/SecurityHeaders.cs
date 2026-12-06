using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace Hostlight.Server;

/// <summary>Response headers that harden the dashboard and API, and opt-in trust of a reverse proxy.</summary>
public static class SecurityHeaders
{
    /// <summary>
    /// The UI is a same-origin SPA with no inline scripts. Vite inlines small font files as data: URLs. Styles allow 'unsafe-inline' because the
    /// chart library (uPlot) and React set element styles; no script can run from a style.
    /// </summary>
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:; " +
        "connect-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";

    public static IApplicationBuilder UseHostlightSecurityHeaders(this IApplicationBuilder app) =>
        app.Use((ctx, next) =>
        {
            var h = ctx.Response.Headers;
            h.ContentSecurityPolicy = ContentSecurityPolicy;
            h.XContentTypeOptions = "nosniff";
            h.XFrameOptions = "DENY";
            h["Referrer-Policy"] = "same-origin";
            h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
            h["Cross-Origin-Opener-Policy"] = "same-origin";
            return next(ctx);
        });

    /// <summary>
    /// Server:TrustedProxies (HOSTLIGHT_TRUSTED_PROXIES): comma-separated addresses or CIDR ranges of
    /// reverse proxies whose X-Forwarded-For and X-Forwarded-Proto are believed. Without it the
    /// headers are ignored, so a client cannot fake its address to dodge the sign-in rate limit.
    /// </summary>
    public static IServiceCollection AddHostlightForwardedHeaders(this IServiceCollection services, IConfiguration config)
    {
        var raw = config["Server:TrustedProxies"] ?? "";
        services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.KnownIPNetworks.Clear();
            o.KnownProxies.Clear();
            foreach (var entry in raw.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
            {
                if (System.Net.IPNetwork.TryParse(entry, out var net))
                {
                    o.KnownIPNetworks.Add(net);
                }
                else if (IPAddress.TryParse(entry, out var ip))
                {
                    o.KnownProxies.Add(ip);
                }
                else
                {
                    throw new InvalidOperationException($"Server:TrustedProxies: '{entry}' is not an IP address or CIDR range.");
                }
            }
        });
        return services;
    }
}

using Hostlight.ControlPlane;
using Hostlight.ControlPlane.Identity;
using Hostlight.Domain;
using Hostlight.Storage.ClickHouse;
using Hostlight.Storage.Postgres;
using Microsoft.AspNetCore.Diagnostics;

namespace Hostlight.Server;

/// <summary>
/// Turns "a database is unreachable" into 503 Service Unavailable with Retry-After for every endpoint that
/// does not handle it itself (for example agent heartbeats during a PostgreSQL outage). Without this they
/// would answer 500, which clients such as OTLP senders treat as permanent.
/// </summary>
internal sealed class UnavailableExceptionHandler(IProblemDetailsService problems, ILogger<UnavailableExceptionHandler> logger) : IExceptionHandler
{
    public static bool IsUnavailable(Exception ex) =>
        ex is CredentialStoreUnavailableException or IdentityUnavailableException or InventoryUnavailableException or ClickHouseUnavailableException
        || PostgresErrors.IsUnavailable(ex);

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (!IsUnavailable(exception) || httpContext.Response.HasStarted)
        {
            return false;
        }
        logger.LogWarning("{Method} {Path} answered 503: a database is unavailable ({Message})",
            httpContext.Request.Method, httpContext.Request.Path, exception.Message);
        httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        httpContext.Response.Headers.RetryAfter = "10";
        return await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails =
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = "Service unavailable",
                Detail = "A database Hostlight depends on is unavailable. Retry in a few seconds.",
            },
        }).ConfigureAwait(false);
    }
}

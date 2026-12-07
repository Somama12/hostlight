using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Hostlight.Storage.Postgres;

public static class ServiceCollectionExtensions
{
    /// <summary>Registers the control-plane DbContext.</summary>
    public static IServiceCollection AddHostlightPostgres(this IServiceCollection services, string connectionString)
    {
        var csb = new NpgsqlConnectionStringBuilder(connectionString);
        if (!connectionString.Contains("GSS", StringComparison.OrdinalIgnoreCase))
        {
            // Kerberos is not used; without this Npgsql probes for libgssapi, which the
            // chiseled runtime image does not ship, and prints an error on every start.
            csb.GssEncryptionMode = GssEncryptionMode.Disable;
        }
        if (!connectionString.Contains("Timeout", StringComparison.OrdinalIgnoreCase))
        {
            // Npgsql waits 15 s per connection attempt by default; with retries a page waited 15-25 s
            // during an outage before it could say PostgreSQL is down.
            csb.Timeout = 5;
        }
        // Short retry delays (EF's default grows to 30 s): retries are for blips, and an outage
        // should become a clear 503 within a few seconds.
        services.AddDbContext<HostlightDbContext>(o => o
            .UseNpgsql(csb.ConnectionString, n => n.EnableRetryOnFailure(3, TimeSpan.FromSeconds(1), null))
            .UseSnakeCaseNamingConvention()
            // EF logs every failed connection and query at Error with a full stack trace: hundreds of
            // ~13 KB entries a minute during a PostgreSQL outage. Callers already report outages (503s,
            // warnings) and other failures still surface as exceptions, so keep these at Debug.
            .ConfigureWarnings(w => w.Log(
                (RelationalEventId.ConnectionError, LogLevel.Debug),
                (CoreEventId.QueryIterationFailed, LogLevel.Debug))));
        return services;
    }
}

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
        services.AddDbContext<HostlightDbContext>(o => o
            .UseNpgsql(csb.ConnectionString, n => n.EnableRetryOnFailure(3))
            .UseSnakeCaseNamingConvention());
        return services;
    }
}

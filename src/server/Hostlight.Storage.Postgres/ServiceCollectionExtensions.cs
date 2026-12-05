using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Hostlight.Storage.Postgres;

public static class ServiceCollectionExtensions
{
    /// <summary>Registers the control-plane DbContext.</summary>
    public static IServiceCollection AddHostlightPostgres(this IServiceCollection services, string connectionString)
    {
        services.AddDbContext<HostlightDbContext>(o => o
            .UseNpgsql(connectionString, n => n.EnableRetryOnFailure(3))
            .UseSnakeCaseNamingConvention());
        return services;
    }
}

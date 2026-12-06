using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Hostlight.Storage.ClickHouse;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddHostlightClickHouse(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ClickHouseOptions>(configuration.GetSection(ClickHouseOptions.Section));
        // One long-lived client; recycling pooled connections keeps DNS changes visible.
        services.AddSingleton(sp => new ClickHouseClient(
            new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), MaxConnectionsPerServer = 32 }),
            sp.GetRequiredService<IOptions<ClickHouseOptions>>()));
        services.AddSingleton<IMetricWriter>(sp => new ClickHouseMetricWriter(
            sp.GetRequiredService<ClickHouseClient>(), sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton<ILogWriter, ClickHouseLogWriter>();
        services.Configure<LogStorageOptions>(configuration.GetSection(LogStorageOptions.Section));
        services.AddTransient<ClickHouseMigrator>();
        services.AddTransient<LogRetention>();
        return services;
    }
}

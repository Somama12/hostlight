using Microsoft.Extensions.DependencyInjection;

namespace Hostlight.Query;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddHostlightQuery(this IServiceCollection services)
    {
        services.AddSingleton<IMetricStore, ClickHouseMetricStore>();
        services.AddSingleton<ILogStore, ClickHouseLogStore>();
        services.AddSingleton<LogTailHub>();
        services.AddSingleton<Domain.ILogFeed>(sp => sp.GetRequiredService<LogTailHub>());
        return services;
    }
}

using Microsoft.Extensions.DependencyInjection;

namespace Hostlight.Query;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddHostlightQuery(this IServiceCollection services)
    {
        services.AddSingleton<IMetricStore, ClickHouseMetricStore>();
        return services;
    }
}

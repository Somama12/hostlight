using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Hostlight.Ingestion;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddHostlightIngestion(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<IngestionOptions>(configuration.GetSection(IngestionOptions.Section));
        services.AddSingleton<IngestionMetrics>();
        services.AddSingleton<MetricsIngestor>();
        services.AddSingleton<LogsIngestor>();
        services.AddGrpc(o =>
        {
            o.MaxReceiveMessageSize = configuration.GetSection(IngestionOptions.Section).Get<IngestionOptions>()?.MaxDecompressedBytes
                ?? new IngestionOptions().MaxDecompressedBytes;
        });
        return services;
    }
}

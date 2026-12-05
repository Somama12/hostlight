using Hostlight.Storage.ClickHouse;
using Hostlight.Storage.Postgres;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Hostlight.Server;

internal sealed class PostgresHealthCheck(IServiceScopeFactory scopes) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var ok = await scope.ServiceProvider.GetRequiredService<HostlightDbContext>().Database.CanConnectAsync(cancellationToken).ConfigureAwait(false);
        return ok ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("PostgreSQL is unreachable");
    }
}

internal sealed class ClickHouseHealthCheck(ClickHouseClient client) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await client.ExecuteAsync("SELECT 1", ct: cancellationToken).ConfigureAwait(false);
            return HealthCheckResult.Healthy();
        }
        catch (ClickHouseUnavailableException ex)
        {
            return HealthCheckResult.Unhealthy("ClickHouse is unreachable", ex);
        }
    }
}

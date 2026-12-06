using Hostlight.Storage.ClickHouse;
using Hostlight.Storage.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Hostlight.Server;

/// <summary>Applies database migrations on startup, waiting for the databases to come up.</summary>
internal static class Startup
{
    public static async Task MigrateAsync(IServiceProvider services, CancellationToken ct)
    {
        var config = services.GetRequiredService<IConfiguration>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Hostlight.Startup");
        var wait = config.GetValue("Startup:DatabaseWaitSeconds", 120);
        var deadline = DateTime.UtcNow.AddSeconds(wait);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using (var scope = services.CreateAsyncScope())
                {
                    // EF Core takes a migration lock, so concurrent server starts are safe.
                    await scope.ServiceProvider.GetRequiredService<HostlightDbContext>().Database.MigrateAsync(ct).ConfigureAwait(false);
                    await scope.ServiceProvider.GetRequiredService<ClickHouseMigrator>().MigrateAsync(ct).ConfigureAwait(false);
                    // The UI setting, if saved, wins over Logs:RetentionDays.
                    await scope.ServiceProvider.GetRequiredService<RetentionSettings>().ApplyAsync(ct).ConfigureAwait(false);
                }
                logger.LogInformation("Database schemas are up to date");
                return;
            }
            catch (Exception ex) when (IsTransient(ex) && DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                logger.LogWarning("Databases not ready (attempt {Attempt}): {Message}. Retrying in 2 s.", attempt, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransient(Exception ex) =>
        ex is ClickHouseUnavailableException or Npgsql.NpgsqlException or System.Net.Sockets.SocketException or TimeoutException
        || (ex is InvalidOperationException && ex.InnerException is Npgsql.NpgsqlException)
        || (ex is Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException);
}

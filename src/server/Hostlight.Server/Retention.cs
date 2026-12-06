using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hostlight.Alerting;
using Hostlight.ControlPlane.Identity;
using Hostlight.Domain;
using Hostlight.Storage.ClickHouse;
using Hostlight.Storage.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Hostlight.Server;

public sealed record TableUsage(string Table, long Rows, long BytesOnDisk);

public sealed record RetentionView(int LogsDays, string LogsDaysSource, DateTimeOffset? LogsDaysUpdatedAt, string? LogsDaysUpdatedBy,
    int MetricsDays, int AlertHistoryDays, int AuditDays, IReadOnlyList<TableUsage> Storage);

public sealed record RetentionInput(int? LogsDays);

/// <summary>
/// Data retention settings. Log retention can be changed in the web UI; the value is stored in PostgreSQL
/// (it then overrides <c>Logs:RetentionDays</c>) and applied to the ClickHouse TTL at once and on every start.
/// Logs are partitioned by day with <c>ttl_only_drop_parts</c>, so a change drops whole days and never rewrites data.
/// </summary>
public sealed class RetentionSettings(HostlightDbContext db, LogRetention logs, ClickHouseClient clickHouse, IConfiguration config,
    IOptions<AlertingOptions> alerting, TimeProvider time)
{
    public const string LogsKey = "logs.retention_days";
    public const int MinLogDays = 1;
    public const int MaxLogDays = 365;

    /// <summary>Raw metric samples (fixed in v0.1: the dashboard's longest range depends on it).</summary>
    public const int MetricsDays = 15;

    private static readonly string[] Tables = ["logs", "metric_samples", "metric_series"];

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    /// <summary>The log retention in effect: the UI setting if one was saved, otherwise the configuration value.</summary>
    public async Task<(int Days, Setting? Saved)> LogDaysAsync(CancellationToken ct)
    {
        var saved = await db.Settings.AsNoTracking().SingleOrDefaultAsync(s => s.TenantId == Tenants.Default && s.Key == LogsKey, ct).ConfigureAwait(false);
        if (saved is not null && int.TryParse(saved.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var days))
        {
            return (days, saved);
        }
        return (config.GetValue(LogStorageOptions.Section + ":RetentionDays", 7), null);
    }

    public async Task ApplyAsync(CancellationToken ct) => await logs.ApplyAsync((await LogDaysAsync(ct).ConfigureAwait(false)).Days, ct).ConfigureAwait(false);

    public async Task<RetentionView> GetAsync(CancellationToken ct)
    {
        var (days, saved) = await LogDaysAsync(ct).ConfigureAwait(false);
        var usage = await StorageAsync(ct).ConfigureAwait(false);
        return new RetentionView(days, saved is null ? "config" : "ui", saved?.UpdatedAt, saved?.UpdatedBy, MetricsDays,
            alerting.Value.HistoryRetentionDays, config.GetValue("Audit:RetentionDays", 365), usage);
    }

    /// <summary>Saves and applies a new log retention. Returns a problem message when the value is out of range.</summary>
    public async Task<string?> SetLogDaysAsync(int? days, string? who, CancellationToken ct)
    {
        if (days is not (>= MinLogDays and <= MaxLogDays))
        {
            return $"Keep logs for {MinLogDays} to {MaxLogDays} days.";
        }
        // ClickHouse first: if it is down, nothing is saved and the request can be retried.
        await logs.ApplyAsync(days.Value, ct).ConfigureAwait(false);
        var value = days.Value.ToString(CultureInfo.InvariantCulture);
        var row = await db.Settings.SingleOrDefaultAsync(s => s.TenantId == Tenants.Default && s.Key == LogsKey, ct).ConfigureAwait(false);
        if (row is null)
        {
            db.Settings.Add(new Setting { TenantId = Tenants.Default, Key = LogsKey, Value = value, UpdatedAt = time.GetUtcNow(), UpdatedBy = who });
        }
        else
        {
            row.Value = value;
            row.UpdatedAt = time.GetUtcNow();
            row.UpdatedBy = who;
        }
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return null;
    }

    private async Task<IReadOnlyList<TableUsage>> StorageAsync(CancellationToken ct)
    {
        var text = await clickHouse.ExecuteAsync("""
            SELECT table, sum(rows) AS rows, sum(bytes_on_disk) AS bytes_on_disk
            FROM system.parts
            WHERE database = currentDatabase() AND active AND table IN ('logs', 'metric_samples', 'metric_series')
            GROUP BY table ORDER BY table
            FORMAT JSONEachRow
            """, ct: ct).ConfigureAwait(false);
        var found = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonSerializer.Deserialize<TableUsage>(l, Json)!)
            .ToDictionary(t => t.Table);
        // A table without data has no parts; report it as empty.
        return [.. Tables.Select(t => found.GetValueOrDefault(t) ?? new TableUsage(t, 0, 0))];
    }
}

/// <summary><c>/api/v1/settings/retention</c> (admin).</summary>
public static class RetentionEndpoints
{
    public static IEndpointRouteBuilder MapRetentionEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/v1/settings/retention").RequireAuthorization(AuthPolicies.Admin)
            .AddEndpointFilter(IdentityEndpoints.RequireClientHeader);
        g.MapGet("", async (RetentionSettings svc, CancellationToken ct) => Results.Ok(await svc.GetAsync(ct).ConfigureAwait(false)));
        g.MapPut("", async Task<IResult> (RetentionInput input, HttpContext http, RetentionSettings svc, IAuditLog audit, CancellationToken ct) =>
        {
            var before = (await svc.LogDaysAsync(ct).ConfigureAwait(false)).Days;
            if (await svc.SetLogDaysAsync(input.LogsDays, http.User.Identity?.Name, ct).ConfigureAwait(false) is { } problem)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid retention", detail: problem);
            }
            await audit.RecordAsync(new AuditEntry(AuditActions.SettingChanged, "setting", RetentionSettings.LogsKey, "Log retention",
                new Dictionary<string, string>
                {
                    ["from_days"] = before.ToString(CultureInfo.InvariantCulture),
                    ["to_days"] = input.LogsDays!.Value.ToString(CultureInfo.InvariantCulture),
                })).ConfigureAwait(false);
            return Results.Ok(await svc.GetAsync(ct).ConfigureAwait(false));
        });
        return app;
    }
}

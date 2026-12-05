using System.Text.RegularExpressions;
using Hostlight.Domain;
using Hostlight.Storage.ClickHouse;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Hostlight.Query;

/// <summary>A host with its inventory details, status and latest values.</summary>
public sealed record HostView
{
    public required Guid Id { get; init; }
    public required string HostName { get; init; }
    public required string Status { get; init; }
    public DateTimeOffset? LastSeenAt { get; init; }
    public DateTimeOffset? LastHeartbeatAt { get; init; }
    public DateTimeOffset EnrolledAt { get; init; }
    public DateTimeOffset? RevokedAt { get; init; }
    public string? MachineId { get; init; }
    public string? OsName { get; init; }
    public string? OsVersion { get; init; }
    public string? OsDescription { get; init; }
    public string? KernelVersion { get; init; }
    public string? Arch { get; init; }
    public string? CpuModel { get; init; }
    public int LogicalCpus { get; init; }
    public long MemoryBytes { get; init; }
    public string? AgentVersion { get; init; }
    /// <summary>Latest values; null when metrics could not be read.</summary>
    public HostSummary? Summary { get; init; }
}

public sealed record HostListResponse(IReadOnlyList<HostView> Hosts, string? NextCursor, bool MetricsAvailable, IReadOnlyList<string> Warnings);

public sealed record HostDetailResponse(HostView Host, bool MetricsAvailable, IReadOnlyList<string> Warnings);

public sealed record MetricInfo(string Name, string Unit, string Type);

public sealed record MetricListResponse(IReadOnlyList<MetricInfo> Metrics);

public sealed record TimeseriesResponse(
    Guid HostId, DateTimeOffset From, DateTimeOffset To, int StepSeconds,
    IReadOnlyList<long> Timestamps, IReadOnlyList<SeriesResult> Series, bool Truncated);

/// <summary>Read API for hosts and their metrics (system-design.md sections 4.3 and 5).</summary>
public static partial class QueryEndpoints
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;
    public const int MaxMetricsPerQuery = 5;
    public const int MaxGroupBy = 3;
    /// <summary>Stored series read per query, before grouping.</summary>
    public const int MaxSeries = 500;
    /// <summary>Lines returned per query, after grouping.</summary>
    public const int MaxGroups = 50;
    private const string MetricsUnavailable = "Metrics are temporarily unavailable (ClickHouse cannot be reached); showing inventory only.";

    [GeneratedRegex(@"^[A-Za-z0-9_.\-:/]{1,255}$")]
    private static partial Regex NameRegex();

    public static IEndpointRouteBuilder MapQueryEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/v1/hosts");
        g.MapGet("", ListHostsAsync);
        g.MapGet("/{id}", GetHostAsync);
        g.MapGet("/{id}/metrics", ListMetricsAsync);
        g.MapGet("/{id}/timeseries", TimeseriesAsync);
        return app;
    }

    private static async Task<IResult> ListHostsAsync(HttpContext http, IHostInventory inventory, IMetricStore store, TimeProvider time,
        ILoggerFactory logs, int? limit, string? cursor, CancellationToken ct)
    {
        var size = limit ?? DefaultPageSize;
        if (size is < 1 or > MaxPageSize)
        {
            return BadRequest($"'limit' must be between 1 and {MaxPageSize}.");
        }
        HostCursor? after = null;
        if (!string.IsNullOrEmpty(cursor) && (after = HostCursor.Decode(cursor)) is null)
        {
            return BadRequest("'cursor' is not valid. Use the next_cursor value from the previous page.");
        }
        IReadOnlyList<HostRecord> page;
        try
        {
            page = await inventory.ListAsync(Tenants.Default, size + 1, after, ct).ConfigureAwait(false);
        }
        catch (InventoryUnavailableException ex)
        {
            return Unavailable(http, logs, ex, "The host inventory (PostgreSQL) is unavailable.");
        }
        var hosts = page.Take(size).ToList();
        var next = page.Count > size ? new HostCursor(hosts[^1].HostName, hosts[^1].AgentId).Encode() : null;
        var now = time.GetUtcNow();
        var (latest, ok) = await TryLatestAsync(store, hosts, now, logs, ct).ConfigureAwait(false);
        var views = hosts.Select(h => ToView(h, now, latest, ok, includeIdentity: false)).ToList();
        return Results.Ok(new HostListResponse(views, next, ok, ok ? [] : [MetricsUnavailable]));
    }

    private static async Task<IResult> GetHostAsync(HttpContext http, string id, IHostInventory inventory, IMetricStore store, TimeProvider time,
        ILoggerFactory logs, CancellationToken ct)
    {
        var (host, error) = await FindHostAsync(http, id, inventory, logs, ct).ConfigureAwait(false);
        if (host is null)
        {
            return error!;
        }
        var now = time.GetUtcNow();
        var (latest, ok) = await TryLatestAsync(store, [host], now, logs, ct).ConfigureAwait(false);
        return Results.Ok(new HostDetailResponse(ToView(host, now, latest, ok, includeIdentity: true), ok, ok ? [] : [MetricsUnavailable]));
    }

    private static async Task<IResult> ListMetricsAsync(HttpContext http, string id, IHostInventory inventory, IMetricStore store,
        ILoggerFactory logs, CancellationToken ct)
    {
        var (host, error) = await FindHostAsync(http, id, inventory, logs, ct).ConfigureAwait(false);
        if (host is null)
        {
            return error!;
        }
        try
        {
            var metrics = await store.ListMetricsAsync(Tenants.Default, AgentKey(host.AgentId), ct).ConfigureAwait(false);
            return Results.Ok(new MetricListResponse([.. metrics.Select(m => new MetricInfo(m.Metric, m.Unit, m.Type))]));
        }
        catch (ClickHouseUnavailableException ex)
        {
            return Unavailable(http, logs, ex, "The metrics store (ClickHouse) is unavailable.");
        }
    }

    private static async Task<IResult> TimeseriesAsync(HttpContext http, string id, IHostInventory inventory, IMetricStore store,
        TimeProvider time, ILoggerFactory logs, string? range, string? from, string? to, string? step, string? agg,
        CancellationToken ct)
    {
        var q = http.Request.Query;
        var metrics = q["metric"].Where(m => !string.IsNullOrEmpty(m)).Select(m => m!).Distinct(StringComparer.Ordinal).ToList();
        if (metrics.Count == 0)
        {
            return BadRequest("Give at least one 'metric', e.g. metric=system.cpu.utilization.");
        }
        if (metrics.Count > MaxMetricsPerQuery)
        {
            return BadRequest($"At most {MaxMetricsPerQuery} metrics per query.");
        }
        if (metrics.FirstOrDefault(m => !NameRegex().IsMatch(m)) is { } badMetric)
        {
            return BadRequest($"'{Truncate(badMetric)}' is not a valid metric name.");
        }
        var groupBy = q["group_by"].SelectMany(v => (v ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.Ordinal).ToList();
        if (groupBy.Count > MaxGroupBy)
        {
            return BadRequest($"At most {MaxGroupBy} 'group_by' labels.");
        }
        if (groupBy.FirstOrDefault(k => !NameRegex().IsMatch(k)) is { } badKey)
        {
            return BadRequest($"'{Truncate(badKey)}' is not a valid label name.");
        }
        Aggregation aggregation = Aggregation.Avg;
        if (!string.IsNullOrEmpty(agg) && !Enum.TryParse(agg, ignoreCase: true, out aggregation))
        {
            return BadRequest("'agg' must be one of avg, min, max, last.");
        }
        var now = time.GetUtcNow();
        if (!QueryWindow.TryResolve(range, from, to, step, now, out var window, out var rangeError))
        {
            return BadRequest(rangeError!);
        }
        var (host, error) = await FindHostAsync(http, id, inventory, logs, ct).ConfigureAwait(false);
        if (host is null)
        {
            return error!;
        }
        try
        {
            var series = await store.FindSeriesAsync(Tenants.Default, AgentKey(host.AgentId), metrics, MaxSeries + 1, ct).ConfigureAwait(false);
            if (series.Count > MaxSeries)
            {
                return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "Too many series",
                    detail: $"The query matches more than {MaxSeries} series. Query fewer metrics.");
            }
            // One extra bucket before the grid gives counter rates a base for the first point.
            var readFrom = window!.GridStart - (series.Any(s => SeriesMath.IsCumulativeCounter(s.Type)) ? window.Step : TimeSpan.Zero);
            var readTo = DateTimeOffset.FromUnixTimeMilliseconds(window.GridStartMs + (window.Points * window.StepMs));
            var buckets = await store.ReadBucketsAsync(Tenants.Default, series, readFrom, readTo, window.Step, ct).ConfigureAwait(false);
            var (lines, truncated) = SeriesMath.Build(window, series, buckets, groupBy, aggregation, MaxGroups);
            var timestamps = Enumerable.Range(0, window.Points).Select(i => (window.GridStartMs + (i * window.StepMs)) / 1000).ToList();
            return Results.Ok(new TimeseriesResponse(host.AgentId, window.From, window.To, (int)window.Step.TotalSeconds, timestamps, lines, truncated));
        }
        catch (ClickHouseUnavailableException ex)
        {
            return Unavailable(http, logs, ex, "The metrics store (ClickHouse) is unavailable.");
        }
    }

    private static async Task<(HostRecord? Host, IResult? Error)> FindHostAsync(HttpContext http, string id, IHostInventory inventory,
        ILoggerFactory logs, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var agentId))
        {
            return (null, NotFound());
        }
        try
        {
            var host = await inventory.FindAsync(Tenants.Default, agentId, ct).ConfigureAwait(false);
            return host is null ? (null, NotFound()) : (host, null);
        }
        catch (InventoryUnavailableException ex)
        {
            return (null, Unavailable(http, logs, ex, "The host inventory (PostgreSQL) is unavailable."));
        }
    }

    private static async Task<(ILookup<string, LatestValue> Latest, bool Ok)> TryLatestAsync(IMetricStore store, IReadOnlyList<HostRecord> hosts,
        DateTimeOffset now, ILoggerFactory logs, CancellationToken ct)
    {
        try
        {
            var values = await store.ReadLatestAsync(Tenants.Default, [.. hosts.Select(h => AgentKey(h.AgentId))], HostSummaryBuilder.Metrics,
                now - HostStatus.LatestLookback, ct).ConfigureAwait(false);
            return (values.ToLookup(v => v.AgentId, StringComparer.Ordinal), true);
        }
        catch (ClickHouseUnavailableException ex)
        {
            logs.CreateLogger("Hostlight.Query").LogWarning(ex, "Latest values unavailable; returning inventory only");
            return (Array.Empty<LatestValue>().ToLookup(v => v.AgentId), false);
        }
    }

    private static HostView ToView(HostRecord h, DateTimeOffset now, ILookup<string, LatestValue> latest, bool metricsOk, bool includeIdentity)
    {
        var summary = metricsOk ? HostSummaryBuilder.Build(latest[AgentKey(h.AgentId)]) : null;
        var lastSample = summary?.LastSampleAt;
        DateTimeOffset? lastSeen = (lastSample, h.LastHeartbeatAt) switch
        {
            ({ } a, { } b) => a > b ? a : b,
            ({ } a, null) => a,
            (null, var b) => b,
        };
        return new HostView
        {
            Id = h.AgentId,
            HostName = h.HostName,
            Status = HostStatus.Compute(now, h, lastSample, metricsOk),
            LastSeenAt = lastSeen,
            LastHeartbeatAt = h.LastHeartbeatAt,
            EnrolledAt = h.EnrolledAt,
            RevokedAt = h.RevokedAt,
            MachineId = includeIdentity ? h.MachineId : null,
            OsName = h.OsName,
            OsVersion = h.OsVersion,
            OsDescription = h.OsDescription,
            KernelVersion = h.KernelVersion,
            Arch = h.Arch,
            CpuModel = h.CpuModel,
            LogicalCpus = h.LogicalCpus,
            MemoryBytes = h.MemoryBytes,
            AgentVersion = h.AgentVersion,
            Summary = summary,
        };
    }

    /// <summary>The label value the ingestion path stamps on every series of an agent.</summary>
    public static string AgentKey(Guid agentId) => agentId.ToString("D");

    private static IResult BadRequest(string detail) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid query", detail: detail);

    private static IResult NotFound() =>
        Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Host not found", detail: "No enrolled host has this id.");

    private static IResult Unavailable(HttpContext http, ILoggerFactory logs, Exception ex, string detail)
    {
        logs.CreateLogger("Hostlight.Query").LogWarning(ex, "Query failed: {Detail}", detail);
        http.Response.Headers.RetryAfter = "10";
        return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Service unavailable", detail: detail);
    }

    private static string Truncate(string s) => s.Length <= 64 ? s : s[..64] + "...";
}

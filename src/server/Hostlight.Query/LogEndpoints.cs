using System.Globalization;
using System.Text.Json;
using Hostlight.Domain;
using Hostlight.Storage.ClickHouse;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hostlight.Query;

/// <summary>A log record as the API returns it. Times are RFC 3339 with nanoseconds.</summary>
public sealed record LogRecordView(
    string Id, string Time, string ObservedTime, string HostId, string HostName, string Service, string Source,
    string Level, int SeverityNumber, string SeverityText, string Body, string? TraceId, string? SpanId,
    IReadOnlyDictionary<string, string> Attributes)
{
    public static LogRecordView From(LogRow r)
    {
        ArgumentNullException.ThrowIfNull(r);
        return new(r.RecordId.ToString("x16", CultureInfo.InvariantCulture), FormatNanos(r.TimeNanos), FormatNanos(r.ObservedNanos),
            r.HostId, r.HostName, r.ServiceName, r.Source, LogSeverity.LevelOf(r.SeverityNumber), r.SeverityNumber, r.SeverityText, r.Body,
            r.TraceId.Length > 0 ? r.TraceId : null, r.SpanId.Length > 0 ? r.SpanId : null,
            r.Attributes.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal));
    }

    public static string FormatNanos(long ns)
    {
        var seconds = Math.DivRem(ns, 1_000_000_000L, out var frac);
        if (frac < 0)
        {
            seconds--;
            frac += 1_000_000_000L;
        }
        var t = DateTimeOffset.FromUnixTimeSeconds(seconds);
        return string.Create(CultureInfo.InvariantCulture, $"{t:yyyy-MM-dd'T'HH:mm:ss}.{frac:D9}Z");
    }
}

public sealed record LogSearchResponse(DateTimeOffset From, DateTimeOffset To, IReadOnlyList<LogRecordView> Records, string? NextCursor);

public sealed record LogHistogramResponse(DateTimeOffset From, DateTimeOffset To, int StepSeconds, IReadOnlyList<long> Timestamps,
    IReadOnlyDictionary<string, long[]> Counts, long Total);

public sealed record LogFacetsResponse(DateTimeOffset From, DateTimeOffset To, IReadOnlyList<FacetValue> Hosts,
    IReadOnlyList<FacetValue> Services, IReadOnlyList<FacetValue> Sources, IReadOnlyList<FacetValue> Levels);

/// <summary>Log search, volume histogram, filter values and live tail (system-design.md section 5, ADR-018).</summary>
public static class LogEndpoints
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 1000;
    public const int FacetLimit = 50;
    public static readonly TimeSpan DefaultRange = TimeSpan.FromHours(1);
    public static readonly TimeSpan TailKeepAlive = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan TailFlushDelay = TimeSpan.FromMilliseconds(250);
    private const int TailBatch = 500;
    private const string Unavailable = "Log storage (ClickHouse) is unavailable.";

    public static IEndpointRouteBuilder MapLogEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/v1/logs");
        g.MapGet("", SearchAsync);
        g.MapGet("/histogram", HistogramAsync);
        g.MapGet("/facets", FacetsAsync);
        g.MapGet("/tail", TailAsync);
        return app;
    }

    private static async Task<IResult> SearchAsync(HttpContext http, ILogStore store, TimeProvider time, ILoggerFactory logs,
        string? range, string? from, string? to, int? limit, string? cursor, CancellationToken ct)
    {
        if (!TryFilter(http, out var filter, out var problem) || !TryWindow(range, from, to, time, out var window, out problem))
        {
            return problem!;
        }
        var size = limit ?? DefaultLimit;
        if (size is < 1 or > MaxLimit)
        {
            return BadRequest($"'limit' must be between 1 and {MaxLimit}.");
        }
        LogCursor? before = null;
        if (!string.IsNullOrEmpty(cursor) && (before = LogCursor.Decode(cursor)) is null)
        {
            return BadRequest("'cursor' is not valid. Use the next_cursor value from the previous page.");
        }
        try
        {
            var rows = await store.SearchAsync(Tenants.Default, filter!, Nanos(window!.From), Nanos(window.To), before, size + 1, ct).ConfigureAwait(false);
            var page = rows.Take(size).ToList();
            var next = rows.Count > size ? new LogCursor(page[^1].TimeNanos, page[^1].RecordId).Encode() : null;
            return Results.Ok(new LogSearchResponse(window.From, window.To, [.. page.Select(LogRecordView.From)], next));
        }
        catch (ClickHouseUnavailableException ex)
        {
            return UnavailableResult(http, logs, ex);
        }
    }

    private static async Task<IResult> HistogramAsync(HttpContext http, ILogStore store, TimeProvider time, ILoggerFactory logs,
        string? range, string? from, string? to, CancellationToken ct)
    {
        if (!TryFilter(http, out var filter, out var problem) || !TryWindow(range, from, to, time, out var window, out problem))
        {
            return problem!;
        }
        // About 60 bars: enough to see a spike, few enough to read.
        var step = Histogram.Step(window!.To - window.From);
        var grid = new QueryWindow(window.From, window.To, step);
        try
        {
            var h = await store.HistogramAsync(Tenants.Default, filter!, grid, ct).ConfigureAwait(false);
            return Results.Ok(new LogHistogramResponse(window.From, window.To, h.StepSeconds, h.Timestamps, h.Counts, h.Total));
        }
        catch (ClickHouseUnavailableException ex)
        {
            return UnavailableResult(http, logs, ex);
        }
    }

    private static async Task<IResult> FacetsAsync(HttpContext http, ILogStore store, TimeProvider time, ILoggerFactory logs,
        string? range, string? from, string? to, CancellationToken ct)
    {
        if (!TryWindow(range, from, to, time, out var window, out var problem))
        {
            return problem!;
        }
        try
        {
            var f = await store.FacetsAsync(Tenants.Default, Nanos(window!.From), Nanos(window.To), FacetLimit, ct).ConfigureAwait(false);
            return Results.Ok(new LogFacetsResponse(window.From, window.To, f.Hosts, f.Services, f.Sources, f.Levels));
        }
        catch (ClickHouseUnavailableException ex)
        {
            return UnavailableResult(http, logs, ex);
        }
    }

    /// <summary>
    /// Server-sent events: "logs" events carry {"records":[...]} (oldest first), "dropped"
    /// events {"count":n} when this client fell behind, and comments keep the connection open.
    /// </summary>
    private static async Task TailAsync(HttpContext http, LogTailHub hub, IOptions<JsonOptions> json, CancellationToken ct)
    {
        if (!TryFilter(http, out var filter, out var problem))
        {
            await problem!.ExecuteAsync(http).ConfigureAwait(false);
            return;
        }
        using var sub = hub.Subscribe(Tenants.Default, filter!);
        if (sub is null)
        {
            http.Response.Headers.RetryAfter = "30";
            await Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Too many live tails",
                detail: "The live tail limit is reached. Close another live tail or try again later.").ExecuteAsync(http).ConfigureAwait(false);
            return;
        }
        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        var opts = json.Value.SerializerOptions;
        await http.Response.WriteAsync(": connected\n\n", ct).ConfigureAwait(false);
        await http.Response.Body.FlushAsync(ct).ConfigureAwait(false);
        long reportedDropped = 0;
        var batch = new List<LogRow>(TailBatch);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(TailKeepAlive);
                bool ready;
                try
                {
                    ready = await sub.Reader.WaitToReadAsync(wait.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await http.Response.WriteAsync(": keep-alive\n\n", ct).ConfigureAwait(false);
                    await http.Response.Body.FlushAsync(ct).ConfigureAwait(false);
                    continue;
                }
                if (!ready)
                {
                    break;
                }
                // Collect what arrives within a short window so one agent batch becomes one event.
                await Task.Delay(TailFlushDelay, ct).ConfigureAwait(false);
                batch.Clear();
                while (batch.Count < TailBatch && sub.Reader.TryRead(out var row))
                {
                    batch.Add(row);
                }
                batch.Sort((a, b) => a.TimeNanos != b.TimeNanos ? a.TimeNanos.CompareTo(b.TimeNanos) : a.RecordId.CompareTo(b.RecordId));
                var payload = JsonSerializer.Serialize(new { records = batch.Select(LogRecordView.From) }, opts);
                await http.Response.WriteAsync($"event: logs\ndata: {payload}\n\n", ct).ConfigureAwait(false);
                var dropped = sub.Dropped;
                if (dropped > reportedDropped)
                {
                    await http.Response.WriteAsync(string.Create(CultureInfo.InvariantCulture,
                        $"event: dropped\ndata: {{\"count\":{dropped - reportedDropped}}}\n\n"), ct).ConfigureAwait(false);
                    reportedDropped = dropped;
                }
                await http.Response.Body.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The client went away.
        }
    }

    internal static bool TryFilter(HttpContext http, out LogFilter? filter, out IResult? problem)
    {
        var q = http.Request.Query;
        static List<string> Values(Microsoft.Extensions.Primitives.StringValues v) =>
            [.. v.SelectMany(x => (x ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Distinct(StringComparer.Ordinal)];
        byte? min = null;
        var level = q["level"].ToString();
        if (level.Length > 0)
        {
            if (LogSeverity.MinNumberOf(level) is not { } n)
            {
                filter = null;
                problem = BadRequest("'level' must be one of trace, debug, info, warn, error, fatal.");
                return false;
            }
            min = n;
        }
        // Services and sources may contain commas (file paths), so they are repeated parameters, never split.
        var baseFilter = new LogFilter
        {
            HostIds = Values(q["host_id"]),
            Services = [.. q["service"].Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).Distinct(StringComparer.Ordinal)],
            Sources = [.. q["source"].Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).Distinct(StringComparer.Ordinal)],
            MinSeverity = min,
        };
        if (!LogQueryParser.TryParse(q["q"].ToString(), baseFilter, out var parsed, out var error))
        {
            filter = null;
            problem = BadRequest(error!);
            return false;
        }
        filter = parsed;
        problem = null;
        return true;
    }

    private static bool TryWindow(string? range, string? from, string? to, TimeProvider time, out QueryWindow? window, out IResult? problem)
    {
        problem = null;
        if (string.IsNullOrEmpty(range) && string.IsNullOrEmpty(from) && string.IsNullOrEmpty(to))
        {
            range = "1h";
        }
        if (!QueryWindow.TryResolve(range, from, to, null, time.GetUtcNow(), out window, out var error))
        {
            problem = BadRequest(error!);
            return false;
        }
        return true;
    }

    private static long Nanos(DateTimeOffset t) => (t.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100;

    private static IResult BadRequest(string detail) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid query", detail: detail);

    private static IResult UnavailableResult(HttpContext http, ILoggerFactory logs, Exception ex)
    {
        logs.CreateLogger("Hostlight.Query").LogWarning(ex, "Log query failed");
        http.Response.Headers.RetryAfter = "10";
        return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Service unavailable", detail: Unavailable);
    }
}

/// <summary>Bar width for the log volume chart.</summary>
public static class Histogram
{
    private static readonly int[] Steps = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 21600, 43200, 86400];

    public static TimeSpan Step(TimeSpan range)
    {
        var wanted = range.TotalSeconds / 60;
        foreach (var s in Steps)
        {
            if (s >= wanted)
            {
                return TimeSpan.FromSeconds(s);
            }
        }
        return TimeSpan.FromSeconds(Steps[^1]);
    }
}

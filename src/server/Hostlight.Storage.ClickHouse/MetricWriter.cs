using System.Collections.Concurrent;

namespace Hostlight.Storage.ClickHouse;

/// <summary>One metric sample row.</summary>
public readonly record struct SampleRow(string TenantId, string MetricName, ulong SeriesId, DateTimeOffset Timestamp, double Value);

/// <summary>One series definition row. Labels must be sorted by key.</summary>
public sealed record SeriesRow(
    string TenantId,
    ulong SeriesId,
    string MetricName,
    string MetricType,
    string Unit,
    bool IsMonotonic,
    IReadOnlyList<KeyValuePair<string, string>> Labels,
    DateTimeOffset Seen);

/// <summary>Writes metrics to ClickHouse. Returns only after the data is durable (ADR-011).</summary>
public interface IMetricWriter
{
    Task WriteAsync(IReadOnlyList<SeriesRow> series, IReadOnlyList<SampleRow> samples, string dedupToken, CancellationToken ct);
}

/// <summary>
/// ClickHouse metric writer. Series rows are written the first time a series is
/// seen by this process and then at most once per <see cref="SeriesRefresh"/> to
/// advance last_seen, so a steady stream of samples does not rewrite every series.
/// </summary>
public sealed class ClickHouseMetricWriter(ClickHouseClient client, TimeProvider time) : IMetricWriter
{
    public static readonly TimeSpan SeriesRefresh = TimeSpan.FromHours(1);
    private const int MaxCachedSeries = 1_000_000;

    internal const string SampleColumns = "tenant_id, metric_name, series_id, ts, value";
    internal const string SeriesColumns = "tenant_id, series_id, metric_name, metric_type, unit, is_monotonic, labels, first_seen, last_seen";

    private readonly ConcurrentDictionary<(string, ulong), long> _written = new();

    public async Task WriteAsync(IReadOnlyList<SeriesRow> series, IReadOnlyList<SampleRow> samples, string dedupToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(series);
        ArgumentNullException.ThrowIfNull(samples);
        var now = time.GetUtcNow();
        var due = series.Where(s => !_written.TryGetValue((s.TenantId, s.SeriesId), out var at) || now.UtcTicks - at > SeriesRefresh.Ticks).ToList();
        if (due.Count > 0)
        {
            await client.InsertRowBinaryAsync("metric_series", SeriesColumns, EncodeSeries(due), dedupToken: null, asyncInsert: true, ct).ConfigureAwait(false);
        }
        if (samples.Count > 0)
        {
            await client.InsertRowBinaryAsync("metric_samples", SampleColumns, EncodeSamples(samples), dedupToken, asyncInsert: true, ct).ConfigureAwait(false);
        }
        if (_written.Count > MaxCachedSeries)
        {
            _written.Clear(); // bounded memory; worst case is one extra series write per series
        }
        foreach (var s in due)
        {
            _written[(s.TenantId, s.SeriesId)] = now.UtcTicks;
        }
    }

    public static byte[] EncodeSamples(IReadOnlyList<SampleRow> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var w = new RowBinaryWriter();
        foreach (var s in samples)
        {
            w.WriteString(s.TenantId);
            w.WriteString(s.MetricName);
            w.WriteUInt64(s.SeriesId);
            w.WriteDateTime64Millis(s.Timestamp);
            w.WriteFloat64(s.Value);
        }
        return w.ToArray();
    }

    public static byte[] EncodeSeries(IReadOnlyList<SeriesRow> series)
    {
        ArgumentNullException.ThrowIfNull(series);
        var w = new RowBinaryWriter();
        foreach (var s in series)
        {
            w.WriteString(s.TenantId);
            w.WriteUInt64(s.SeriesId);
            w.WriteString(s.MetricName);
            w.WriteString(s.MetricType);
            w.WriteString(s.Unit);
            w.WriteBool(s.IsMonotonic);
            w.WriteMap(s.Labels);
            w.WriteDateTime64Millis(s.Seen);
            w.WriteDateTime64Millis(s.Seen);
        }
        return w.ToArray();
    }
}

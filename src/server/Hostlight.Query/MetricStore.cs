using System.Globalization;
using System.Text.Json;
using Hostlight.Storage.ClickHouse;

namespace Hostlight.Query;

/// <summary>Latest value of one series for one host.</summary>
public sealed record LatestValue(string AgentId, string Metric, IReadOnlyDictionary<string, string> Labels, double Value, DateTimeOffset At);

/// <summary>Aggregates of one series over a window (alert evaluation).</summary>
public sealed record WindowStats(string AgentId, IReadOnlyDictionary<string, string> Labels, string MetricType, double Avg, double Min, double Max,
    double Last, DateTimeOffset LastAt, long Count);

/// <summary>Metric reads needed by the query API and alert evaluation.</summary>
public interface IMetricStore
{
    Task<IReadOnlyList<SeriesMeta>> FindSeriesAsync(string tenantId, string agentId, IReadOnlyList<string> metrics, int limit, CancellationToken ct);

    Task<IReadOnlyList<BucketStats>> ReadBucketsAsync(string tenantId, IReadOnlyList<SeriesMeta> series, DateTimeOffset rangeStart, DateTimeOffset rangeEnd,
        TimeSpan bucketWidth, CancellationToken ct);

    Task<IReadOnlyList<LatestValue>> ReadLatestAsync(string tenantId, IReadOnlyList<string> agentIds, IReadOnlyList<string> metrics,
        DateTimeOffset since, CancellationToken ct);

    Task<IReadOnlyList<(string Metric, string Unit, string Type)>> ListMetricsAsync(string tenantId, string agentId, CancellationToken ct);

    /// <summary>
    /// Per-series avg/min/max/last of one metric over [rangeStart, rangeEnd) for every host, keeping only series
    /// whose labels equal <paramref name="filters"/>.
    /// </summary>
    Task<IReadOnlyList<WindowStats>> ReadWindowAsync(string tenantId, string metric, IReadOnlyDictionary<string, string> filters,
        DateTimeOffset rangeStart, DateTimeOffset rangeEnd, CancellationToken ct);

    /// <summary>Time of the newest sample per host since <paramref name="since"/> (any metric).</summary>
    Task<IReadOnlyDictionary<string, DateTimeOffset>> ReadLastSeenAsync(string tenantId, string probeMetric, DateTimeOffset since, CancellationToken ct);
}

/// <summary>
/// ClickHouse implementation. Every statement filters on tenant_id and the
/// metric name first, matching the sort keys of metric_series and metric_samples
/// (tenant_id, metric_name, series_id[, ts]), so reads touch only the relevant
/// granules. Values travel as server-side parameters, never in the SQL text.
/// </summary>
public sealed class ClickHouseMetricStore(ClickHouseClient client) : IMetricStore
{
    public const string AgentLabel = "hostlight.agent.id";

    /// <summary>Per-query guards: a runaway query fails fast instead of starving ingestion.</summary>
    private static readonly Dictionary<string, string> Limits = new(StringComparer.Ordinal)
    {
        ["max_execution_time"] = "15",
        ["max_result_rows"] = "500000",
        ["result_overflow_mode"] = "throw",
    };

    public async Task<IReadOnlyList<SeriesMeta>> FindSeriesAsync(string tenantId, string agentId, IReadOnlyList<string> metrics, int limit,
        CancellationToken ct)
    {
        const string sql = """
            SELECT series_id, any(metric_name), any(metric_type), any(unit), any(labels)
            FROM metric_series
            WHERE tenant_id = {tenant:String} AND metric_name IN {metrics:Array(String)} AND labels[{agent_label:String}] = {agent:String}
            GROUP BY series_id
            ORDER BY series_id
            LIMIT {limit:UInt32}
            """;
        var rows = await client.QueryRowsAsync(sql, new Dictionary<string, string>
        {
            ["tenant"] = tenantId,
            ["metrics"] = ClickHouseClient.ArrayParam(metrics),
            ["agent_label"] = AgentLabel,
            ["agent"] = agentId,
            ["limit"] = limit.ToString(CultureInfo.InvariantCulture),
        }, Limits, ct).ConfigureAwait(false);
        return [.. rows.Select(r => new SeriesMeta(r[0].GetUInt64(), r[1].GetString()!, r[2].GetString()!, r[3].GetString()!, Labels(r[4])))];
    }

    public async Task<IReadOnlyList<BucketStats>> ReadBucketsAsync(string tenantId, IReadOnlyList<SeriesMeta> series, DateTimeOffset rangeStart,
        DateTimeOffset rangeEnd, TimeSpan bucketWidth, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (series.Count == 0)
        {
            return [];
        }
        const string sql = """
            SELECT series_id,
                    intDiv(toUnixTimestamp64Milli(ts), {step:Int64}) * {step:Int64} AS bucket,
                    avg(value), min(value), max(value), sum(value),
                    argMax(value, ts), toUnixTimestamp64Milli(max(ts)),
                    argMin(value, ts), toUnixTimestamp64Milli(min(ts))
            FROM metric_samples
            WHERE tenant_id = {tenant:String}
                AND metric_name IN {metrics:Array(String)}
                AND series_id IN {ids:Array(UInt64)}
                AND ts >= fromUnixTimestamp64Milli({from:Int64}) AND ts < fromUnixTimestamp64Milli({to:Int64})
            GROUP BY series_id, bucket
            ORDER BY series_id, bucket
            """;
        var rows = await client.QueryRowsAsync(sql, new Dictionary<string, string>
        {
            ["tenant"] = tenantId,
            ["metrics"] = ClickHouseClient.ArrayParam(series.Select(s => s.Metric).Distinct(StringComparer.Ordinal)),
            ["ids"] = "[" + string.Join(',', series.Select(s => s.SeriesId.ToString(CultureInfo.InvariantCulture))) + "]",
            ["step"] = ((long)bucketWidth.TotalMilliseconds).ToString(CultureInfo.InvariantCulture),
            ["from"] = rangeStart.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            ["to"] = rangeEnd.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
        }, Limits, ct).ConfigureAwait(false);
        return [.. rows.Select(r => new BucketStats(r[0].GetUInt64(), r[1].GetInt64(), Num(r[2]), Num(r[3]), Num(r[4]), Num(r[5]), Num(r[6]), r[7].GetInt64(), Num(r[8]), r[9].GetInt64()))];
    }

    public async Task<IReadOnlyList<LatestValue>> ReadLatestAsync(string tenantId, IReadOnlyList<string> agentIds, IReadOnlyList<string> metrics,
        DateTimeOffset since, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(agentIds);
        if (agentIds.Count == 0)
        {
            return [];
        }
        const string sql = """
            WITH series AS
            (
                SELECT series_id, any(metric_name) AS metric, any(labels) AS lbls
                FROM metric_series
                WHERE tenant_id = {tenant:String} AND metric_name IN {metrics:Array(String)}
                    AND labels[{agent_label:String}] IN {agents:Array(String)}
                GROUP BY series_id
            )
            SELECT lbls[{agent_label:String}], metric, lbls, l.v, l.t
            FROM
            (
                SELECT series_id, argMax(value, ts) AS v, toUnixTimestamp64Milli(max(ts)) AS t
                FROM metric_samples
                WHERE tenant_id = {tenant:String} AND metric_name IN {metrics:Array(String)}
                    AND series_id IN (SELECT series_id FROM series)
                    AND ts >= fromUnixTimestamp64Milli({since:Int64})
                GROUP BY series_id
            ) AS l
            INNER JOIN series USING (series_id)
            """;
        var rows = await client.QueryRowsAsync(sql, new Dictionary<string, string>
        {
            ["tenant"] = tenantId,
            ["metrics"] = ClickHouseClient.ArrayParam(metrics),
            ["agent_label"] = AgentLabel,
            ["agents"] = ClickHouseClient.ArrayParam(agentIds),
            ["since"] = since.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
        }, Limits, ct).ConfigureAwait(false);
        return [.. rows.Select(r => new LatestValue(r[0].GetString()!, r[1].GetString()!, Labels(r[2]), Num(r[3]),
            DateTimeOffset.FromUnixTimeMilliseconds(r[4].GetInt64())))];
    }

    public async Task<IReadOnlyList<(string Metric, string Unit, string Type)>> ListMetricsAsync(string tenantId, string agentId, CancellationToken ct)
    {
        const string sql = """
            SELECT metric_name, any(unit), any(metric_type)
            FROM metric_series
            WHERE tenant_id = {tenant:String} AND labels[{agent_label:String}] = {agent:String}
            GROUP BY metric_name
            ORDER BY metric_name
            LIMIT 1000
            """;
        var rows = await client.QueryRowsAsync(sql, new Dictionary<string, string>
        {
            ["tenant"] = tenantId,
            ["agent_label"] = AgentLabel,
            ["agent"] = agentId,
        }, Limits, ct).ConfigureAwait(false);
        return [.. rows.Select(r => (r[0].GetString()!, r[1].GetString()!, r[2].GetString()!))];
    }

    /// <summary>At most this many label filters per rule, so SQL size stays bounded.</summary>
    public const int MaxFilters = 8;

    public async Task<IReadOnlyList<WindowStats>> ReadWindowAsync(string tenantId, string metric, IReadOnlyDictionary<string, string> filters,
        DateTimeOffset rangeStart, DateTimeOffset rangeEnd, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filters);
        if (filters.Count > MaxFilters)
        {
            throw new ArgumentException($"At most {MaxFilters} label filters.", nameof(filters));
        }
        var p = new Dictionary<string, string>
        {
            ["tenant"] = tenantId,
            ["metric"] = ClickHouseClient.EscapeParam(metric),
            ["agent_label"] = AgentLabel,
            ["from"] = rangeStart.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            ["to"] = rangeEnd.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
        };
        var where = new System.Text.StringBuilder();
        var n = 0;
        foreach (var (k, v) in filters.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            // Keys and values are parameters; only the parameter names are part of the SQL text.
            where.Append(CultureInfo.InvariantCulture, $" AND labels[{{fk{n}:String}}] = {{fv{n}:String}}");
            // HTTP parameters are parsed with TSV escaping: a backslash or tab in a value
            // (e.g. a Windows-style or escaped mount point) must be escaped to match.
            p[$"fk{n}"] = ClickHouseClient.EscapeParam(k);
            p[$"fv{n}"] = ClickHouseClient.EscapeParam(v);
            n++;
        }
        var sql = $$"""
            WITH series AS
            (
                SELECT series_id, any(labels) AS lbls, any(metric_type) AS mtype
                FROM metric_series
                WHERE tenant_id = {tenant:String} AND metric_name = {metric:String}{{where}}
                GROUP BY series_id
            )
            SELECT lbls[{agent_label:String}], lbls, mtype, w.a, w.mn, w.mx, w.l, w.t, w.c
            FROM
            (
                SELECT series_id, avg(value) AS a, min(value) AS mn, max(value) AS mx, argMax(value, ts) AS l,
                    toUnixTimestamp64Milli(max(ts)) AS t, count() AS c
                FROM metric_samples
                WHERE tenant_id = {tenant:String} AND metric_name = {metric:String}
                    AND series_id IN (SELECT series_id FROM series)
                    AND ts >= fromUnixTimestamp64Milli({from:Int64}) AND ts < fromUnixTimestamp64Milli({to:Int64})
                GROUP BY series_id
            ) AS w
            INNER JOIN series USING (series_id)
            """;
        var rows = await client.QueryRowsAsync(sql, p, Limits, ct).ConfigureAwait(false);
        return [.. rows.Select(r => new WindowStats(r[0].GetString()!, Labels(r[1]), r[2].GetString()!, Num(r[3]), Num(r[4]), Num(r[5]), Num(r[6]),
            DateTimeOffset.FromUnixTimeMilliseconds(r[7].GetInt64()), ParseCount(r[8])))];
    }

    public async Task<IReadOnlyDictionary<string, DateTimeOffset>> ReadLastSeenAsync(string tenantId, string probeMetric, DateTimeOffset since,
        CancellationToken ct)
    {
        const string sql = """
            SELECT lbls[{agent_label:String}] AS agent, toUnixTimestamp64Milli(max(l.t))
            FROM
            (
                SELECT series_id, max(ts) AS t
                FROM metric_samples
                WHERE tenant_id = {tenant:String} AND metric_name = {metric:String} AND ts >= fromUnixTimestamp64Milli({since:Int64})
                GROUP BY series_id
            ) AS l
            INNER JOIN
            (
                SELECT series_id, any(labels) AS lbls FROM metric_series
                WHERE tenant_id = {tenant:String} AND metric_name = {metric:String}
                GROUP BY series_id
            ) AS s USING (series_id)
            GROUP BY agent
            """;
        var rows = await client.QueryRowsAsync(sql, new Dictionary<string, string>
        {
            ["tenant"] = tenantId,
            ["metric"] = probeMetric,
            ["agent_label"] = AgentLabel,
            ["since"] = since.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
        }, Limits, ct).ConfigureAwait(false);
        var result = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var r in rows)
        {
            result[r[0].GetString()!] = DateTimeOffset.FromUnixTimeMilliseconds(r[1].GetInt64());
        }
        return result;
    }

    /// <summary>UInt64 arrives as a JSON string unless output_format_json_quote_64bit_integers=0.</summary>
    private static long ParseCount(JsonElement e) =>
        e.ValueKind == JsonValueKind.String ? long.Parse(e.GetString()!, CultureInfo.InvariantCulture) : e.GetInt64();

    /// <summary>NaN and infinity arrive as null (output_format_json_quote_denormals=0).</summary>
    private static double Num(JsonElement e) => e.ValueKind == JsonValueKind.Number ? e.GetDouble() : double.NaN;

    private static Dictionary<string, string> Labels(JsonElement e)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in e.EnumerateObject())
        {
            d[p.Name] = p.Value.GetString() ?? "";
        }
        return d;
    }
}

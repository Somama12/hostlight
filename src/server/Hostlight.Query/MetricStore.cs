using System.Globalization;
using System.Text.Json;
using Hostlight.Storage.ClickHouse;

namespace Hostlight.Query;

/// <summary>Latest value of one series for one host.</summary>
public sealed record LatestValue(string AgentId, string Metric, IReadOnlyDictionary<string, string> Labels, double Value, DateTimeOffset At);

/// <summary>Metric reads needed by the query API.</summary>
public interface IMetricStore
{
    Task<IReadOnlyList<SeriesMeta>> FindSeriesAsync(string tenantId, string agentId, IReadOnlyList<string> metrics, int limit, CancellationToken ct);

    Task<IReadOnlyList<BucketStats>> ReadBucketsAsync(string tenantId, IReadOnlyList<SeriesMeta> series, DateTimeOffset rangeStart, DateTimeOffset rangeEnd,
        TimeSpan bucketWidth, CancellationToken ct);

    Task<IReadOnlyList<LatestValue>> ReadLatestAsync(string tenantId, IReadOnlyList<string> agentIds, IReadOnlyList<string> metrics,
        DateTimeOffset since, CancellationToken ct);

    Task<IReadOnlyList<(string Metric, string Unit, string Type)>> ListMetricsAsync(string tenantId, string agentId, CancellationToken ct);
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

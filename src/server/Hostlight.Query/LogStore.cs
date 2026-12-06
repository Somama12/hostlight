using System.Globalization;
using System.Text;
using System.Text.Json;
using Hostlight.Domain;
using Hostlight.Storage.ClickHouse;

namespace Hostlight.Query;

/// <summary>Position after the last record of a page (records are ordered by time, then id, newest first).</summary>
public sealed record LogCursor(long TimeNanos, ulong RecordId)
{
    public string Encode() => Convert.ToBase64String(Encoding.UTF8.GetBytes(
        string.Create(CultureInfo.InvariantCulture, $"{TimeNanos}:{RecordId}"))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static LogCursor? Decode(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > 64)
        {
            return null;
        }
        try
        {
            var b64 = s.Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + ((4 - (b64.Length % 4)) % 4), '=');
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(b64)).Split(':');
            return parts.Length == 2
                && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ts)
                && ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                ? new LogCursor(ts, id) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

public sealed record FacetValue(string Value, string Label, long Count);

public sealed record LogFacets(IReadOnlyList<FacetValue> Hosts, IReadOnlyList<FacetValue> Services, IReadOnlyList<FacetValue> Sources,
    IReadOnlyList<FacetValue> Levels);

/// <summary>Counts per time bucket and level; <see cref="Counts"/> is keyed by level name.</summary>
public sealed record LogHistogram(IReadOnlyList<long> Timestamps, int StepSeconds, IReadOnlyDictionary<string, long[]> Counts, long Total);

public interface ILogStore
{
    Task<IReadOnlyList<LogRow>> SearchAsync(string tenant, LogFilter filter, long fromNs, long toNs, LogCursor? before, int limit, CancellationToken ct);
    Task<LogHistogram> HistogramAsync(string tenant, LogFilter filter, QueryWindow window, CancellationToken ct);
    Task<LogFacets> FacetsAsync(string tenant, long fromNs, long toNs, int limit, CancellationToken ct);
    /// <summary>Number of matching records (log-search alerts).</summary>
    Task<long> CountAsync(string tenant, LogFilter filter, long fromNs, long toNs, CancellationToken ct);
}

/// <summary>Builds the WHERE clause for a <see cref="LogFilter"/> with server-side parameters only.</summary>
public static class LogSql
{
    public static string Where(string tenant, LogFilter filter, long fromNs, long toNs, Dictionary<string, string> p)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(p);
        var sb = new StringBuilder("tenant_id = {tenant:String} AND ts >= fromUnixTimestamp64Nano({from_ns:Int64}) AND ts < fromUnixTimestamp64Nano({to_ns:Int64})");
        p["tenant"] = ClickHouseClient.EscapeParam(tenant);
        p["from_ns"] = fromNs.ToString(CultureInfo.InvariantCulture);
        p["to_ns"] = toNs.ToString(CultureInfo.InvariantCulture);
        In(sb, p, "host_id", "h", filter.HostIds);
        In(sb, p, "host_name", "hn", filter.HostNames);
        In(sb, p, "service_name", "s", filter.Services);
        In(sb, p, "source", "src", filter.Sources);
        if (filter.MinSeverity is { } min)
        {
            sb.Append(" AND severity_number >= {min_sev:UInt8}");
            p["min_sev"] = min.ToString(CultureInfo.InvariantCulture);
        }
        for (var i = 0; i < filter.Terms.Count; i++)
        {
            sb.Append(CultureInfo.InvariantCulture, $" AND body ILIKE {{t{i}:String}}");
            p[$"t{i}"] = ClickHouseClient.EscapeParam(LikePattern(filter.Terms[i]));
        }
        for (var i = 0; i < filter.ExcludedTerms.Count; i++)
        {
            sb.Append(CultureInfo.InvariantCulture, $" AND NOT (body ILIKE {{x{i}:String}})");
            p[$"x{i}"] = ClickHouseClient.EscapeParam(LikePattern(filter.ExcludedTerms[i]));
        }
        for (var i = 0; i < filter.Attributes.Count; i++)
        {
            var a = filter.Attributes[i];
            sb.Append(CultureInfo.InvariantCulture, $" AND attributes[{{ak{i}:String}}] {(a.Exclude ? "!=" : "=")} {{av{i}:String}}");
            p[$"ak{i}"] = ClickHouseClient.EscapeParam(a.Key);
            p[$"av{i}"] = ClickHouseClient.EscapeParam(a.Value);
        }
        return sb.ToString();
    }

    /// <summary>A LIKE pattern matching <paramref name="term"/> anywhere: %, _ and \ are escaped.</summary>
    public static string LikePattern(string term)
    {
        ArgumentNullException.ThrowIfNull(term);
        var sb = new StringBuilder("%", term.Length + 4);
        foreach (var c in term)
        {
            if (c is '%' or '_' or '\\')
            {
                sb.Append('\\');
            }
            sb.Append(c);
        }
        return sb.Append('%').ToString();
    }

    private static void In(StringBuilder sb, Dictionary<string, string> p, string column, string prefix, IReadOnlyList<string> values)
    {
        if (values.Count == 0)
        {
            return;
        }
        sb.Append(" AND ").Append(column).Append(" IN (");
        for (var i = 0; i < values.Count; i++)
        {
            sb.Append(i == 0 ? "" : ", ").Append(CultureInfo.InvariantCulture, $"{{{prefix}{i}:String}}");
            p[$"{prefix}{i}"] = ClickHouseClient.EscapeParam(values[i]);
        }
        sb.Append(')');
    }
}

public sealed class ClickHouseLogStore(ClickHouseClient client) : ILogStore
{
    private static readonly Dictionary<string, string> Settings = new()
    {
        ["max_execution_time"] = "15",
        ["max_result_rows"] = "100000",
        ["result_overflow_mode"] = "throw",
    };

    private const string Columns = "toUnixTimestamp64Nano(ts), toUnixTimestamp64Nano(observed_ts), record_id, host_id, host_name, service_name, "
        + "source, severity_number, severity_text, body, trace_id, span_id, attributes";

    public async Task<IReadOnlyList<LogRow>> SearchAsync(string tenant, LogFilter filter, long fromNs, long toNs, LogCursor? before, int limit,
        CancellationToken ct)
    {
        var p = new Dictionary<string, string>(StringComparer.Ordinal);
        var where = LogSql.Where(tenant, filter, fromNs, toNs, p);
        if (before is not null)
        {
            where += " AND ts <= fromUnixTimestamp64Nano({c_ts:Int64}) AND (ts < fromUnixTimestamp64Nano({c_ts:Int64}) OR record_id < {c_id:UInt64})";
            p["c_ts"] = before.TimeNanos.ToString(CultureInfo.InvariantCulture);
            p["c_id"] = before.RecordId.ToString(CultureInfo.InvariantCulture);
        }
        p["limit"] = limit.ToString(CultureInfo.InvariantCulture);
        var rows = await client.QueryRowsAsync($"SELECT {Columns} FROM logs WHERE {where} ORDER BY ts DESC, record_id DESC LIMIT {{limit:UInt32}}",
            p, Settings, ct).ConfigureAwait(false);
        return [.. rows.Select(r => ToRow(tenant, r))];
    }

    public async Task<LogHistogram> HistogramAsync(string tenant, LogFilter filter, QueryWindow window, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(window);
        var p = new Dictionary<string, string>(StringComparer.Ordinal);
        var fromNs = window.GridStartMs * 1_000_000;
        var toNs = window.To.ToUnixTimeMilliseconds() * 1_000_000;
        var where = LogSql.Where(tenant, filter, fromNs, toNs, p);
        p["step"] = ((long)window.Step.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        var rows = await client.QueryRowsAsync($$"""
            SELECT toUnixTimestamp(toStartOfInterval(ts, toIntervalSecond({step:UInt32}))) AS b,
                    multiIf(severity_number >= 21, 'fatal', severity_number >= 17, 'error', severity_number >= 13, 'warn',
                            severity_number >= 9, 'info', severity_number >= 5, 'debug', severity_number >= 1, 'trace', 'unknown') AS lvl,
                    count()
            FROM logs WHERE {{where}}
            GROUP BY b, lvl
            """, p, Settings, ct).ConfigureAwait(false);
        var points = window.Points;
        var stepS = (long)window.Step.TotalSeconds;
        var startS = window.GridStartMs / 1000;
        var counts = new Dictionary<string, long[]>(StringComparer.Ordinal);
        long total = 0;
        foreach (var r in rows)
        {
            var i = (int)((r[0].GetInt64() - startS) / stepS);
            if (i < 0 || i >= points)
            {
                continue;
            }
            var lvl = r[1].GetString()!;
            if (!counts.TryGetValue(lvl, out var arr))
            {
                counts[lvl] = arr = new long[points];
            }
            var n = r[2].GetInt64();
            arr[i] += n;
            total += n;
        }
        var ts = Enumerable.Range(0, points).Select(i => startS + (i * stepS)).ToList();
        return new LogHistogram(ts, (int)stepS, counts, total);
    }

    public async Task<long> CountAsync(string tenant, LogFilter filter, long fromNs, long toNs, CancellationToken ct)
    {
        var p = new Dictionary<string, string>(StringComparer.Ordinal);
        var where = LogSql.Where(tenant, filter, fromNs, toNs, p);
        var rows = await client.QueryRowsAsync($"SELECT count() FROM logs WHERE {where}", p, Settings, ct).ConfigureAwait(false);
        return rows.Count == 0 ? 0 : rows[0][0].GetInt64();
    }

    public async Task<LogFacets> FacetsAsync(string tenant, long fromNs, long toNs, int limit, CancellationToken ct)
    {
        var p = new Dictionary<string, string>(StringComparer.Ordinal);
        var where = LogSql.Where(tenant, new LogFilter(), fromNs, toNs, p);
        p["limit"] = limit.ToString(CultureInfo.InvariantCulture);
        async Task<IReadOnlyList<FacetValue>> Top(string valueExpr, string labelExpr)
        {
            var rows = await client.QueryRowsAsync(
                $"SELECT {valueExpr} AS v, {labelExpr}, count() AS n FROM logs WHERE {where} GROUP BY v ORDER BY n DESC, v LIMIT {{limit:UInt32}}",
                p, Settings, ct).ConfigureAwait(false);
            return [.. rows.Select(r => new FacetValue(Str(r[0]), Str(r[1]), r[2].GetInt64()))];
        }
        var hosts = await Top("host_id", "any(host_name)").ConfigureAwait(false);
        var services = await Top("service_name", "any(service_name)").ConfigureAwait(false);
        var sources = await Top("source", "any(source)").ConfigureAwait(false);
        var levels = await Top(
            "multiIf(severity_number >= 21, 'fatal', severity_number >= 17, 'error', severity_number >= 13, 'warn', severity_number >= 9, 'info', severity_number >= 5, 'debug', severity_number >= 1, 'trace', 'unknown')",
            "''").ConfigureAwait(false);
        return new LogFacets(hosts, services, sources, [.. levels.Select(l => l with { Label = l.Value })]);
    }

    private static string Str(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.ToString();

    private static LogRow ToRow(string tenant, JsonElement r) => new()
    {
        TenantId = tenant,
        TimeNanos = r[0].GetInt64(),
        ObservedNanos = r[1].GetInt64(),
        RecordId = r[2].GetUInt64(),
        HostId = r[3].GetString()!,
        HostName = r[4].GetString()!,
        ServiceName = r[5].GetString()!,
        Source = r[6].GetString()!,
        SeverityNumber = r[7].GetByte(),
        SeverityText = r[8].GetString()!,
        Body = r[9].GetString()!,
        TraceId = r[10].GetString()!,
        SpanId = r[11].GetString()!,
        Attributes = [.. r[12].EnumerateObject().Select(o => new KeyValuePair<string, string>(o.Name, o.Value.GetString() ?? ""))],
    };
}

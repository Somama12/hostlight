using System.Globalization;
using System.IO.Hashing;
using System.Text;
using Hostlight.Domain;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Common.V1;

namespace Hostlight.Ingestion;

/// <summary>Log rows from one request plus the records that were refused.</summary>
public sealed record LogConversionResult(IReadOnlyList<LogRow> Rows, long Rejected, string? RejectionMessage);

/// <summary>
/// Converts OTLP logs into <see cref="LogRow"/>s (system-design.md section 4.4, ADR-018).
/// Records are refused only for timestamps outside the accepted window; oversized
/// bodies and attributes are cut instead, because dropping a log line loses more
/// than shortening it.
/// </summary>
public static class OtlpLogsConverter
{
    public const string TruncatedAttribute = "hostlight.truncated";
    public const string FilePathAttribute = "log.file.path";
    public const string SourceAttribute = "hostlight.log.source";
    public const string DefaultSource = "otlp";
    public const string UnknownService = "unknown_service";

    public static LogConversionResult Convert(ExportLogsServiceRequest request, IngestPrincipal principal, string dedupToken,
        DateTimeOffset now, IngestionOptions limits)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(limits);
        var nowNs = ToNanos(now);
        var minNs = ToNanos(now - limits.MaxLogAge);
        var maxNs = ToNanos(now + limits.MaxFutureSkew);
        // Logs from an ingest key belong to no enrolled host: any host id the sender claims is dropped.
        var agentId = principal.AgentId?.ToString("D");
        var rows = new List<LogRow>();
        long tooOld = 0, tooNew = 0;
        var index = 0;

        foreach (var rl in request.ResourceLogs)
        {
            var resource = Attributes(rl.Resource?.Attributes, limits, out _);
            if (agentId is null)
            {
                resource.Remove(OtlpMetricsConverter.AgentIdLabel);
            }
            else
            {
                resource[OtlpMetricsConverter.AgentIdLabel] = agentId;
            }
            var hostName = resource.GetValueOrDefault("host.name") ?? "";
            var service = resource.GetValueOrDefault("service.name") is { Length: > 0 } s ? s : UnknownService;
            var resourceList = Sorted(resource);
            foreach (var sl in rl.ScopeLogs)
            {
                foreach (var lr in sl.LogRecords)
                {
                    var position = index++;
                    var observed = lr.ObservedTimeUnixNano > 0 ? (long)Math.Min(lr.ObservedTimeUnixNano, long.MaxValue) : nowNs;
                    var ts = lr.TimeUnixNano > 0 ? (long)Math.Min(lr.TimeUnixNano, long.MaxValue) : observed;
                    if (ts < minNs)
                    {
                        tooOld++;
                        continue;
                    }
                    if (ts > maxNs)
                    {
                        tooNew++;
                        continue;
                    }
                    var attrs = Attributes(lr.Attributes, limits, out var cut);
                    if (!string.IsNullOrEmpty(lr.EventName))
                    {
                        attrs["event.name"] = Cut(lr.EventName, limits.MaxLabelValueLength);
                    }
                    var body = OtlpMetricsConverter.Stringify(lr.Body);
                    var json = limits.ParseJsonLogs && lr.Body?.ValueCase == AnyValue.ValueOneofCase.StringValue && body.Length <= limits.MaxLogBodyLength
                        ? JsonLogParser.TryParse(body, limits.MaxLabelsPerSeries, limits.MaxLabelNameLength, limits.MaxLabelValueLength)
                        : null;
                    if (json is not null)
                    {
                        // Attributes sent with the record win over fields of the same name in the line.
                        foreach (var (k, v) in json.Fields)
                        {
                            if (attrs.Count >= limits.MaxLabelsPerSeries)
                            {
                                cut = true;
                                break;
                            }
                            attrs.TryAdd(k, v);
                        }
                        cut |= json.Cut;
                        if (json.Message is not null)
                        {
                            body = json.Message;
                        }
                    }
                    if (body.Length > limits.MaxLogBodyLength)
                    {
                        body = body[..limits.MaxLogBodyLength];
                        cut = true;
                    }
                    if (cut)
                    {
                        attrs[TruncatedAttribute] = "true";
                    }
                    var number = (int)lr.SeverityNumber;
                    var severity = number is > 0 and <= 24 ? (byte)number : LogSeverity.FromText(lr.SeverityText);
                    var severityText = !string.IsNullOrWhiteSpace(lr.SeverityText)
                        ? Cut(lr.SeverityText.Trim(), 32)
                        : severity > 0 ? LogSeverity.LevelOf(severity).ToUpperInvariant() : "";
                    if (json is { Severity: > 0 } && (severity == 0 || attrs.ContainsKey(FilePathAttribute) || attrs.ContainsKey(SourceAttribute)))
                    {
                        // The line's own level field is more reliable than the agent's guess from the text;
                        // a severity an SDK set explicitly is kept.
                        severity = json.Severity;
                        severityText = Cut(json.SeverityText ?? "", 32);
                    }
                    var source = attrs.GetValueOrDefault(FilePathAttribute) is { Length: > 0 } path ? path
                        : attrs.GetValueOrDefault(SourceAttribute) is { Length: > 0 } src ? src
                        : DefaultSource;
                    rows.Add(new LogRow
                    {
                        TenantId = principal.TenantId,
                        TimeNanos = ts,
                        ObservedNanos = observed,
                        RecordId = RecordId(dedupToken, position),
                        HostId = agentId ?? "",
                        HostName = hostName,
                        ServiceName = Cut(service, 255),
                        Source = Cut(source, 1024),
                        SeverityNumber = severity,
                        SeverityText = severityText,
                        Body = body,
                        TraceId = lr.TraceId.Length == 16 ? System.Convert.ToHexStringLower(lr.TraceId.Span) : "",
                        SpanId = lr.SpanId.Length == 8 ? System.Convert.ToHexStringLower(lr.SpanId.Span) : "",
                        Attributes = Sorted(attrs),
                        Resource = resourceList,
                    });
                }
            }
        }
        var rejected = tooOld + tooNew;
        string? message = null;
        if (rejected > 0)
        {
            var parts = new List<string>();
            if (tooOld > 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{tooOld} records older than {limits.MaxLogAge.TotalDays:0.#} days"));
            }
            if (tooNew > 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{tooNew} records more than {limits.MaxFutureSkew.TotalMinutes:0} minutes in the future (check the sender's clock)"));
            }
            message = "Rejected " + string.Join("; ", parts) + ".";
        }
        return new LogConversionResult(rows, rejected, message);
    }

    public static int CountRecords(ExportLogsServiceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var n = 0;
        foreach (var rl in request.ResourceLogs)
        {
            foreach (var sl in rl.ScopeLogs)
            {
                n += sl.LogRecords.Count;
            }
        }
        return n;
    }

    /// <summary>Deterministic per record, so a retried batch produces the same ids.</summary>
    public static ulong RecordId(string dedupToken, int position)
    {
        ArgumentNullException.ThrowIfNull(dedupToken);
        var h = new XxHash64();
        h.Append(Encoding.UTF8.GetBytes(dedupToken));
        Span<byte> b = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(b, position);
        h.Append(b);
        return h.GetCurrentHashAsUInt64();
    }

    private static Dictionary<string, string> Attributes(IEnumerable<KeyValue>? kvs, IngestionOptions limits, out bool cut)
    {
        cut = false;
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        if (kvs is null)
        {
            return d;
        }
        foreach (var kv in kvs)
        {
            if (d.Count >= limits.MaxLabelsPerSeries)
            {
                cut = true;
                break;
            }
            if (kv.Key.Length == 0)
            {
                continue;
            }
            var key = kv.Key.Length > limits.MaxLabelNameLength ? kv.Key[..limits.MaxLabelNameLength] : kv.Key;
            var value = OtlpMetricsConverter.Stringify(kv.Value);
            if (value.Length > limits.MaxLabelValueLength)
            {
                value = value[..limits.MaxLabelValueLength];
                cut = true;
            }
            d[key] = value;
        }
        return d;
    }

    private static List<KeyValuePair<string, string>> Sorted(Dictionary<string, string> d) =>
        [.. d.OrderBy(kv => kv.Key, StringComparer.Ordinal)];

    private static string Cut(string s, int n) => s.Length <= n ? s : s[..n];

    private static long ToNanos(DateTimeOffset t) => (t.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100;
}

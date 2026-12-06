using System.Buffers.Binary;
using System.Globalization;
using System.IO.Hashing;
using System.Text;
using System.Text.Json.Nodes;
using Hostlight.Storage.ClickHouse;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;

namespace Hostlight.Ingestion;

/// <summary>Rows to write plus the number of points refused and why.</summary>
public sealed record ConversionResult(IReadOnlyList<SeriesRow> Series, IReadOnlyList<SampleRow> Samples, long Rejected, string? RejectionMessage);

/// <summary>
/// Converts OTLP metrics into series and sample rows. Gauges and sums are
/// supported (ADR-003, M1); histogram types are refused and reported back as
/// partial success until they are implemented.
/// </summary>
public static class OtlpMetricsConverter
{
    private const uint NoRecordedValueFlag = 1;

    /// <summary>Resource attribute that ties a series to the enrolled agent (and so to one host).</summary>
    public const string AgentIdLabel = "hostlight.agent.id";

    /// <summary>
    /// Converts a request. When <paramref name="agentId"/> is given (the authenticated
    /// agent), it overwrites any <c>hostlight.agent.id</c> the sender put in the resource,
    /// so one agent's key cannot write into another host's series (ADR-015).
    /// </summary>
    public static ConversionResult Convert(ExportMetricsServiceRequest request, string tenantId, DateTimeOffset now, IngestionOptions limits,
        string? agentId = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(limits);
        var series = new Dictionary<ulong, SeriesRow>();
        var samples = new List<SampleRow>();
        var rejections = new Rejections();
        var minTs = now - limits.MaxAge;
        var maxTs = now + limits.MaxFutureSkew;

        foreach (var rm in request.ResourceMetrics)
        {
            var resourceLabels = new Dictionary<string, string>(StringComparer.Ordinal);
            if (rm.Resource is not null)
            {
                foreach (var kv in rm.Resource.Attributes)
                {
                    resourceLabels[kv.Key] = Stringify(kv.Value);
                }
            }
            foreach (var sm in rm.ScopeMetrics)
            {
                foreach (var m in sm.Metrics)
                {
                    var (type, monotonic, points) = Classify(m);
                    if (points is null)
                    {
                        rejections.Add(CountPoints(m), $"metric type {m.DataCase} is not supported yet");
                        continue;
                    }
                    if (string.IsNullOrEmpty(m.Name) || m.Name.Length > limits.MaxMetricNameLength)
                    {
                        rejections.Add(points.Count, $"metric name must be 1 to {limits.MaxMetricNameLength} characters");
                        continue;
                    }
                    foreach (var p in points)
                    {
                        if ((p.Flags & NoRecordedValueFlag) != 0)
                        {
                            continue;
                        }
                        double value;
                        switch (p.ValueCase)
                        {
                            case NumberDataPoint.ValueOneofCase.AsDouble: value = p.AsDouble; break;
                            case NumberDataPoint.ValueOneofCase.AsInt: value = p.AsInt; break;
                            default: rejections.Add(1, "data point has no value"); continue;
                        }
                        if (!double.IsFinite(value))
                        {
                            rejections.Add(1, "data point value is NaN or infinite");
                            continue;
                        }
                        var ts = p.TimeUnixNano == 0 ? now : DateTimeOffset.FromUnixTimeMilliseconds((long)(p.TimeUnixNano / 1_000_000));
                        if (ts < minTs || ts > maxTs)
                        {
                            rejections.Add(1, "timestamp is outside the accepted window (check the sender's clock)");
                            continue;
                        }
                        var labels = new Dictionary<string, string>(resourceLabels, StringComparer.Ordinal);
                        foreach (var kv in p.Attributes)
                        {
                            labels[kv.Key] = Stringify(kv.Value);
                        }
                        if (agentId is not null)
                        {
                            labels[AgentIdLabel] = agentId;
                        }
                        else
                        {
                            // Ingest keys (and tests) send no agent: a claimed host id is never trusted.
                            labels.Remove(AgentIdLabel);
                        }
                        if (Validate(labels, limits) is { } problem)
                        {
                            rejections.Add(1, problem);
                            continue;
                        }
                        var sorted = labels.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
                        var id = SeriesId(m.Name, sorted);
                        if (!series.ContainsKey(id))
                        {
                            series[id] = new SeriesRow(tenantId, id, m.Name, type, m.Unit ?? "", monotonic, sorted, now);
                        }
                        samples.Add(new SampleRow(tenantId, m.Name, id, ts, value));
                        if (samples.Count > limits.MaxPointsPerRequest)
                        {
                            throw new PayloadTooLargeException($"more than {limits.MaxPointsPerRequest} data points in one request");
                        }
                    }
                }
            }
        }
        return new ConversionResult([.. series.Values], samples, rejections.Count, rejections.Message);
    }

    /// <summary>xxHash64 of the metric name and the sorted labels, each length-prefixed.</summary>
    public static ulong SeriesId(string metricName, IReadOnlyList<KeyValuePair<string, string>> sortedLabels)
    {
        ArgumentNullException.ThrowIfNull(metricName);
        ArgumentNullException.ThrowIfNull(sortedLabels);
        var h = new XxHash64();
        Append(h, metricName);
        foreach (var (k, v) in sortedLabels)
        {
            Append(h, k);
            Append(h, v);
        }
        return h.GetCurrentHashAsUInt64();
    }

    private static void Append(XxHash64 h, string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, bytes.Length);
        h.Append(len);
        h.Append(bytes);
    }

    private static (string Type, bool Monotonic, IReadOnlyList<NumberDataPoint>? Points) Classify(Metric m) => m.DataCase switch
    {
        Metric.DataOneofCase.Gauge => ("gauge", false, m.Gauge.DataPoints),
        Metric.DataOneofCase.Sum => (
            (m.Sum.AggregationTemporality == AggregationTemporality.Delta ? "delta_" : "") + (m.Sum.IsMonotonic ? "counter" : "updowncounter"),
            m.Sum.IsMonotonic,
            m.Sum.DataPoints),
        _ => ("", false, null),
    };

    private static int CountPoints(Metric m) => m.DataCase switch
    {
        Metric.DataOneofCase.Histogram => m.Histogram.DataPoints.Count,
        Metric.DataOneofCase.ExponentialHistogram => m.ExponentialHistogram.DataPoints.Count,
        Metric.DataOneofCase.Summary => m.Summary.DataPoints.Count,
        _ => 0,
    };

    private static string? Validate(Dictionary<string, string> labels, IngestionOptions limits)
    {
        if (labels.Count > limits.MaxLabelsPerSeries)
        {
            return $"more than {limits.MaxLabelsPerSeries} attributes on one series";
        }
        foreach (var (k, v) in labels)
        {
            if (k.Length == 0 || k.Length > limits.MaxLabelNameLength)
            {
                return $"attribute names must be 1 to {limits.MaxLabelNameLength} characters";
            }
            if (v.Length > limits.MaxLabelValueLength)
            {
                return $"attribute '{k}' value is longer than {limits.MaxLabelValueLength} characters";
            }
        }
        return null;
    }

    /// <summary>Renders an attribute value as a label string.</summary>
    public static string Stringify(AnyValue? v) => v?.ValueCase switch
    {
        AnyValue.ValueOneofCase.StringValue => v.StringValue,
        AnyValue.ValueOneofCase.BoolValue => v.BoolValue ? "true" : "false",
        AnyValue.ValueOneofCase.IntValue => v.IntValue.ToString(CultureInfo.InvariantCulture),
        AnyValue.ValueOneofCase.DoubleValue => v.DoubleValue.ToString("R", CultureInfo.InvariantCulture),
        AnyValue.ValueOneofCase.BytesValue => System.Convert.ToBase64String(v.BytesValue.Span),
        AnyValue.ValueOneofCase.ArrayValue or AnyValue.ValueOneofCase.KvlistValue => ToJson(v)?.ToJsonString() ?? "",
        _ => "",
    };

    /// <summary>Arrays and key/value lists become compact JSON, e.g. ["a","b"] or {"k":1}.</summary>
    private static JsonNode? ToJson(AnyValue? v) => v?.ValueCase switch
    {
        AnyValue.ValueOneofCase.StringValue => JsonValue.Create(v.StringValue),
        AnyValue.ValueOneofCase.BoolValue => JsonValue.Create(v.BoolValue),
        AnyValue.ValueOneofCase.IntValue => JsonValue.Create(v.IntValue),
        AnyValue.ValueOneofCase.DoubleValue => double.IsFinite(v.DoubleValue) ? JsonValue.Create(v.DoubleValue) : JsonValue.Create(Stringify(v)),
        AnyValue.ValueOneofCase.BytesValue => JsonValue.Create(Stringify(v)),
        AnyValue.ValueOneofCase.ArrayValue => new JsonArray([.. v.ArrayValue.Values.Select(ToJson)]),
        AnyValue.ValueOneofCase.KvlistValue => new JsonObject(v.KvlistValue.Values
            .GroupBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(g => KeyValuePair.Create(g.Key, ToJson(g.Last().Value)))),
        _ => null,
    };

    private sealed class Rejections
    {
        public long Count { get; private set; }
        private readonly List<string> _reasons = [];

        public void Add(long n, string reason)
        {
            if (n <= 0)
            {
                return;
            }
            Count += n;
            if (_reasons.Count < 3 && !_reasons.Contains(reason))
            {
                _reasons.Add(reason);
            }
        }

        public string? Message => _reasons.Count == 0 ? null : string.Join("; ", _reasons);
    }
}

/// <summary>The request is larger than the configured limits allow (HTTP 413).</summary>
public sealed class PayloadTooLargeException : Exception
{
    public PayloadTooLargeException() { }
    public PayloadTooLargeException(string message) : base(message) { }
    public PayloadTooLargeException(string message, Exception inner) : base(message, inner) { }
}

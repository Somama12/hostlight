using Google.Protobuf;
using Hostlight.Ingestion;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;

namespace Hostlight.UnitTests;

public class OtlpMetricsConverterTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-05T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    private static readonly IngestionOptions Limits = new();

    private static ulong Nanos(DateTimeOffset t) => (ulong)t.ToUnixTimeMilliseconds() * 1_000_000UL;

    private static KeyValue Kv(string k, string v) => new() { Key = k, Value = new AnyValue { StringValue = v } };

    private static ExportMetricsServiceRequest Request(params Metric[] metrics)
    {
        var sm = new ScopeMetrics();
        sm.Metrics.AddRange(metrics);
        var rm = new ResourceMetrics { Resource = new Resource() };
        rm.Resource.Attributes.Add(Kv("host.name", "web-1"));
        rm.Resource.Attributes.Add(Kv("host.id", "abc"));
        rm.ScopeMetrics.Add(sm);
        var req = new ExportMetricsServiceRequest();
        req.ResourceMetrics.Add(rm);
        return req;
    }

    private static NumberDataPoint Point(double v, DateTimeOffset? t = null, params KeyValue[] attrs)
    {
        var p = new NumberDataPoint { AsDouble = v, TimeUnixNano = Nanos(t ?? Now) };
        p.Attributes.AddRange(attrs);
        return p;
    }

    private static Metric Gauge(string name, params NumberDataPoint[] points)
    {
        var g = new Gauge();
        g.DataPoints.AddRange(points);
        return new Metric { Name = name, Unit = "1", Gauge = g };
    }

    [Fact]
    public void Gauge_and_sum_become_series_and_samples()
    {
        var sum = new Sum { IsMonotonic = true, AggregationTemporality = AggregationTemporality.Cumulative };
        sum.DataPoints.Add(new NumberDataPoint { AsInt = 42, TimeUnixNano = Nanos(Now), Attributes = { Kv("network.io.direction", "receive") } });
        var req = Request(
            Gauge("system.cpu.utilization", Point(0.25, null, Kv("cpu.mode", "user")), Point(0.75, null, Kv("cpu.mode", "idle"))),
            new Metric { Name = "system.network.io", Unit = "By", Sum = sum });

        var r = OtlpMetricsConverter.Convert(req, "default", Now, Limits);

        Assert.Equal(0, r.Rejected);
        Assert.Equal(3, r.Samples.Count);
        Assert.Equal(3, r.Series.Count);
        var net = Assert.Single(r.Series, s => s.MetricName == "system.network.io");
        Assert.Equal("counter", net.MetricType);
        Assert.True(net.IsMonotonic);
        Assert.Equal("By", net.Unit);
        Assert.Equal(["host.id", "host.name", "network.io.direction"], net.Labels.Select(l => l.Key));
        Assert.Equal(42, Assert.Single(r.Samples, s => s.SeriesId == net.SeriesId).Value);
        Assert.All(r.Samples, s => Assert.Equal(Now, s.Timestamp));
    }

    [Fact]
    public void Sum_types_are_named_by_temporality_and_monotonicity()
    {
        var delta = new Sum { IsMonotonic = false, AggregationTemporality = AggregationTemporality.Delta };
        delta.DataPoints.Add(Point(1));
        var r = OtlpMetricsConverter.Convert(Request(new Metric { Name = "m", Sum = delta }), "t", Now, Limits);
        Assert.Equal("delta_updowncounter", Assert.Single(r.Series).MetricType);
    }

    [Fact]
    public void Series_id_is_stable_and_order_independent()
    {
        var a = OtlpMetricsConverter.Convert(Request(Gauge("m", Point(1, null, Kv("a", "1"), Kv("b", "2")))), "t", Now, Limits);
        var b = OtlpMetricsConverter.Convert(Request(Gauge("m", Point(5, Now.AddSeconds(-15), Kv("b", "2"), Kv("a", "1")))), "t", Now, Limits);
        var c = OtlpMetricsConverter.Convert(Request(Gauge("m", Point(1, null, Kv("a", "1"), Kv("b", "3")))), "t", Now, Limits);
        Assert.Equal(a.Series[0].SeriesId, b.Series[0].SeriesId);
        Assert.NotEqual(a.Series[0].SeriesId, c.Series[0].SeriesId);
        // Length prefixes prevent ambiguous concatenations.
        Assert.NotEqual(
            OtlpMetricsConverter.SeriesId("m", [new("ab", "c")]),
            OtlpMetricsConverter.SeriesId("m", [new("a", "bc")]));
    }

    [Fact]
    public void Point_attributes_override_resource_attributes()
    {
        var r = OtlpMetricsConverter.Convert(Request(Gauge("m", Point(1, null, Kv("host.name", "override")))), "t", Now, Limits);
        Assert.Equal("override", r.Series[0].Labels.Single(l => l.Key == "host.name").Value);
    }

    [Fact]
    public void Invalid_points_are_rejected_and_counted()
    {
        var hist = new Histogram();
        hist.DataPoints.Add(new HistogramDataPoint());
        hist.DataPoints.Add(new HistogramDataPoint());
        var tooManyLabels = Enumerable.Range(0, 70).Select(i => Kv("k" + i, "v")).ToArray();
        var req = Request(
            Gauge("ok", Point(1)),
            Gauge("future", Point(1, Now.AddHours(2))),
            Gauge("old", Point(1, Now.AddDays(-16))),
            Gauge("nan", Point(double.NaN)),
            Gauge("labels", Point(1, null, tooManyLabels)),
            Gauge("", Point(1)),
            Gauge("novalue", new NumberDataPoint { TimeUnixNano = Nanos(Now) }),
            new Metric { Name = "h", Histogram = hist });

        var r = OtlpMetricsConverter.Convert(req, "t", Now, Limits);

        Assert.Equal("ok", Assert.Single(r.Samples).MetricName);
        Assert.Equal(8, r.Rejected);
        Assert.NotNull(r.RejectionMessage);
    }

    [Fact]
    public void No_recorded_value_flag_is_skipped_silently_and_zero_time_means_now()
    {
        var flagged = Point(1);
        flagged.Flags = 1;
        var r = OtlpMetricsConverter.Convert(Request(Gauge("m", flagged, new NumberDataPoint { AsDouble = 3 })), "t", Now, Limits);
        Assert.Equal(0, r.Rejected);
        var s = Assert.Single(r.Samples);
        Assert.Equal(Now, s.Timestamp);
    }

    [Fact]
    public void Too_many_points_throws_payload_too_large()
    {
        var limits = new IngestionOptions { MaxPointsPerRequest = 2 };
        Assert.Throws<PayloadTooLargeException>(() =>
            OtlpMetricsConverter.Convert(Request(Gauge("m", Point(1), Point(2), Point(3))), "t", Now, limits));
    }

    [Fact]
    public void Non_string_attributes_are_stringified()
    {
        Assert.Equal("true", OtlpMetricsConverter.Stringify(new AnyValue { BoolValue = true }));
        Assert.Equal("-7", OtlpMetricsConverter.Stringify(new AnyValue { IntValue = -7 }));
        Assert.Equal("0.5", OtlpMetricsConverter.Stringify(new AnyValue { DoubleValue = 0.5 }));
        Assert.Equal("AQI=", OtlpMetricsConverter.Stringify(new AnyValue { BytesValue = ByteString.CopyFrom(1, 2) }));
        var arr = new AnyValue { ArrayValue = new ArrayValue() };
        arr.ArrayValue.Values.Add(new AnyValue { StringValue = "x" });
        arr.ArrayValue.Values.Add(new AnyValue { IntValue = 2 });
        Assert.Equal("[\"x\",2]", OtlpMetricsConverter.Stringify(arr));
        var kv = new AnyValue { KvlistValue = new KeyValueList() };
        kv.KvlistValue.Values.Add(Kv("a", "b"));
        Assert.Equal("{\"a\":\"b\"}", OtlpMetricsConverter.Stringify(kv));
    }

    [Fact]
    public void Authenticated_agent_id_overrides_sender_supplied_agent_id()
    {
        var req = Request(Gauge("m", Point(1, null, Kv("hostlight.agent.id", "spoofed-point"))));
        req.ResourceMetrics[0].Resource.Attributes.Add(Kv("hostlight.agent.id", "spoofed-resource"));

        var r = OtlpMetricsConverter.Convert(req, "t", Now, Limits, agentId: "real-agent");

        var series = Assert.Single(r.Series);
        Assert.Contains(series.Labels, kv => kv.Key == "hostlight.agent.id" && kv.Value == "real-agent");
        Assert.Single(series.Labels, kv => kv.Key == "hostlight.agent.id");
    }

    [Fact]
    public void Without_an_agent_id_a_sender_supplied_agent_id_is_removed()
    {
        var req = Request(Gauge("m", Point(1)));
        req.ResourceMetrics[0].Resource.Attributes.Add(Kv("hostlight.agent.id", "from-sender"));

        var r = OtlpMetricsConverter.Convert(req, "t", Now, Limits);

        // An ingest key has no host identity, so it must not be able to claim one.
        Assert.DoesNotContain(Assert.Single(r.Series).Labels, kv => kv.Key == "hostlight.agent.id");
    }
}

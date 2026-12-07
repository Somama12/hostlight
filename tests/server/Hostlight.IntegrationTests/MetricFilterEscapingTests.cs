using System.Net;
using Hostlight.Domain;
using Hostlight.Query;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;

namespace Hostlight.IntegrationTests;

/// <summary>
/// Security review: label filters (from alert rules) reach ClickHouse as HTTP query parameters, which are
/// parsed with TSV escaping. Values with a backslash or tab must still match exactly, and never change the query.
/// </summary>
public sealed class MetricFilterEscapingTests(Databases db) : IAsyncLifetime
{
    private readonly HostlightApp _app = new(db, "hostlight_escaping");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => _app.DisposeAsync();

    [Theory]
    [InlineData(@"C:\data")]
    [InlineData("/mnt/with\ttab")]
    [InlineData(@"/mnt/x\040y")]
    [InlineData("/' OR 1=1 --")]
    public async Task Filter_values_with_special_characters_match_exactly(string mount)
    {
        var (_, key) = await _app.EnrollAsync("machine-escape-" + Math.Abs(mount.GetHashCode(StringComparison.Ordinal)), "escape-host");
        var now = DateTimeOffset.UtcNow;
        var g = new Gauge();
        g.DataPoints.Add(new NumberDataPoint { AsDouble = 0.42, TimeUnixNano = Otlp.Nanos(now.AddSeconds(-5)), Attributes = { Otlp.Kv("system.filesystem.mountpoint", mount) } });
        g.DataPoints.Add(new NumberDataPoint { AsDouble = 0.99, TimeUnixNano = Otlp.Nanos(now.AddSeconds(-5)), Attributes = { Otlp.Kv("system.filesystem.mountpoint", mount + "-other") } });
        var rm = new ResourceMetrics { Resource = new Resource() };
        rm.Resource.Attributes.Add(Otlp.Kv("host.name", "escape-host"));
        var sm = new ScopeMetrics();
        sm.Metrics.Add(new Metric { Name = "system.filesystem.utilization", Unit = "1", Gauge = g });
        rm.ScopeMetrics.Add(sm);
        var req = new ExportMetricsServiceRequest();
        req.ResourceMetrics.Add(rm);
        using var client = _app.CreateClient();
        using (var resp = await client.SendAsync(Otlp.Post(req, key, Guid.NewGuid().ToString("N")), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        var store = _app.Services.GetRequiredService<IMetricStore>();
        var rows = await store.ReadWindowAsync(Tenants.Default, "system.filesystem.utilization",
            new Dictionary<string, string> { ["system.filesystem.mountpoint"] = mount }, now.AddMinutes(-1), now.AddSeconds(1), Ct);
        var row = Assert.Single(rows);
        Assert.Equal(0.42, row.Avg, 6);
    }
}

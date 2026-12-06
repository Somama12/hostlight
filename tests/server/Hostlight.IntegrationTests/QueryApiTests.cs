using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;

namespace Hostlight.IntegrationTests;

/// <summary>
/// Query API against real PostgreSQL and ClickHouse. Data goes in through the real
/// OTLP ingestion endpoint with an enrolled agent's key, as the agent sends it.
/// </summary>
public sealed class QueryApiTests(Databases db) : IAsyncLifetime
{
    private readonly HostlightApp _app = new(db, "hostlight_query");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Aligned to a 30 s boundary, recent enough to be "online" for the last sample.
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(-3).ToUnixTimeSeconds() / 60 * 60);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>One collection cycle shaped like the agent's output.</summary>
    private static ExportMetricsServiceRequest Cycle(string hostName, DateTimeOffset at, double idle, long rxBytes, double memUsed, string? spoofAgentId = null)
    {
        var rm = new ResourceMetrics { Resource = new Resource() };
        rm.Resource.Attributes.Add(Otlp.Kv("service.name", "hostlight-agent"));
        rm.Resource.Attributes.Add(Otlp.Kv("host.name", hostName));
        if (spoofAgentId is not null)
        {
            rm.Resource.Attributes.Add(Otlp.Kv("hostlight.agent.id", spoofAgentId));
        }
        var ts = Otlp.Nanos(at);
        var cpu = new Gauge();
        cpu.DataPoints.Add(new NumberDataPoint { AsDouble = idle, TimeUnixNano = ts, Attributes = { Otlp.Kv("cpu.mode", "idle") } });
        cpu.DataPoints.Add(new NumberDataPoint { AsDouble = 1 - idle, TimeUnixNano = ts, Attributes = { Otlp.Kv("cpu.mode", "user") } });
        var net = new Sum { IsMonotonic = true, AggregationTemporality = AggregationTemporality.Cumulative };
        net.DataPoints.Add(new NumberDataPoint { AsInt = rxBytes, TimeUnixNano = ts, Attributes = { Otlp.Kv("network.interface.name", "eth0"), Otlp.Kv("network.io.direction", "receive") } });
        net.DataPoints.Add(new NumberDataPoint { AsInt = rxBytes / 2, TimeUnixNano = ts, Attributes = { Otlp.Kv("network.interface.name", "eth0"), Otlp.Kv("network.io.direction", "transmit") } });
        var mem = new Sum { IsMonotonic = false, AggregationTemporality = AggregationTemporality.Cumulative };
        mem.DataPoints.Add(new NumberDataPoint { AsDouble = memUsed, TimeUnixNano = ts, Attributes = { Otlp.Kv("system.memory.state", "used") } });
        var limit = new Sum { IsMonotonic = false, AggregationTemporality = AggregationTemporality.Cumulative };
        limit.DataPoints.Add(new NumberDataPoint { AsDouble = 8e9, TimeUnixNano = ts });
        var uptime = new Gauge();
        uptime.DataPoints.Add(new NumberDataPoint { AsDouble = 1000, TimeUnixNano = ts });
        var sm = new ScopeMetrics();
        sm.Metrics.Add(new Metric { Name = "system.cpu.utilization", Unit = "1", Gauge = cpu });
        sm.Metrics.Add(new Metric { Name = "system.network.io", Unit = "By", Sum = net });
        sm.Metrics.Add(new Metric { Name = "system.memory.usage", Unit = "By", Sum = mem });
        sm.Metrics.Add(new Metric { Name = "system.memory.limit", Unit = "By", Sum = limit });
        sm.Metrics.Add(new Metric { Name = "system.uptime", Unit = "s", Gauge = uptime });
        rm.ScopeMetrics.Add(sm);
        var req = new ExportMetricsServiceRequest();
        req.ResourceMetrics.Add(rm);
        return req;
    }

    private static async Task SendAsync(HttpClient client, string key, ExportMetricsServiceRequest req)
    {
        using var resp = await client.SendAsync(Otlp.Post(req, key, Guid.NewGuid().ToString()), Ct);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string url, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var resp = await client.GetAsync(url, Ct);
        var body = await resp.Content.ReadAsStringAsync(Ct);
        Assert.True(resp.StatusCode == expected, $"{url}: expected {expected}, got {resp.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    [Fact]
    public async Task Timeseries_returns_aligned_values_and_counter_rates_for_the_selected_host_only()
    {
        var (a, keyA) = await _app.EnrollAsync("machine-query-a001", "query-a");
        var (_, keyB) = await _app.EnrollAsync("machine-query-b001", "query-b");
        using var client = await _app.CreateSignedInClientAsync();
        // Host A: samples every 30 s; 3000 B received per 30 s = 100 B/s. One cycle skipped at T0+90.
        long[] offsets = [0, 30, 60, 120];
        foreach (var o in offsets)
        {
            await SendAsync(client, keyA, Cycle("query-a", T0.AddSeconds(o + 5), idle: 0.75, rxBytes: 10_000 + (o * 100), memUsed: 2e9));
        }
        // Host B reports very different values in the same window; they must not leak into A.
        await SendAsync(client, keyB, Cycle("query-b", T0.AddSeconds(35), idle: 0.1, rxBytes: 9_999_999, memUsed: 7e9));

        var from = Iso(T0);
        var to = Iso(T0.AddSeconds(150));
        var cpu = await GetJsonAsync(client, $"/api/v1/hosts/{a}/timeseries?metric=system.cpu.utilization&group_by=cpu.mode&from={from}&to={to}&step=30s");
        Assert.Equal(30, cpu.GetProperty("step_seconds").GetInt32());
        var ts = cpu.GetProperty("timestamps").EnumerateArray().Select(t => t.GetInt64()).ToList();
        Assert.Equal(5, ts.Count);
        Assert.Equal(T0.ToUnixTimeSeconds(), ts[0]);
        var series = cpu.GetProperty("series").EnumerateArray().ToList();
        Assert.Equal(["idle", "user"], series.Select(s => s.GetProperty("labels").GetProperty("cpu.mode").GetString()));
        var idle = series[0].GetProperty("values").EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Null ? (double?)null : v.GetDouble()).ToList();
        Assert.Equal(new double?[] { 0.75, 0.75, 0.75, null, 0.75 }, idle);
        Assert.Equal("gauge", series[0].GetProperty("kind").GetString());

        var net = await GetJsonAsync(client, $"/api/v1/hosts/{a}/timeseries?metric=system.network.io&group_by=network.io.direction&from={from}&to={to}&step=30s");
        var rx = net.GetProperty("series").EnumerateArray().Single(s => s.GetProperty("labels").GetProperty("network.io.direction").GetString() == "receive");
        Assert.Equal("By/s", rx.GetProperty("unit").GetString());
        Assert.Equal("rate", rx.GetProperty("kind").GetString());
        var rates = rx.GetProperty("values").EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Null ? (double?)null : v.GetDouble()).ToList();
        // First point has no earlier sample; the bucket after the skipped cycle has no adjacent base.
        Assert.Equal(new double?[] { null, 100, 100, null, null }, rates);

        // Two metrics in one query, no grouping: one line per metric.
        var multi = await GetJsonAsync(client, $"/api/v1/hosts/{a}/timeseries?metric=system.memory.usage&metric=system.memory.limit&from={from}&to={to}&step=1m");
        Assert.Equal(["system.memory.limit", "system.memory.usage"], multi.GetProperty("series").EnumerateArray().Select(s => s.GetProperty("metric").GetString()));
        Assert.Equal(2e9, multi.GetProperty("series")[1].GetProperty("values")[0].GetDouble());
    }

    [Fact]
    public async Task Sender_supplied_agent_id_cannot_write_into_another_hosts_series()
    {
        var (victim, _) = await _app.EnrollAsync("machine-query-victim", "victim");
        var (attacker, attackerKey) = await _app.EnrollAsync("machine-query-attack", "attacker");
        using var client = await _app.CreateSignedInClientAsync();
        await SendAsync(client, attackerKey, Cycle("victim", T0.AddSeconds(5), 0.5, 1, 1, spoofAgentId: victim.ToString()));

        var range = $"from={Iso(T0)}&to={Iso(T0.AddMinutes(1))}";
        var victimData = await GetJsonAsync(client, $"/api/v1/hosts/{victim}/timeseries?metric=system.cpu.utilization&{range}");
        Assert.Empty(victimData.GetProperty("series").EnumerateArray());
        var attackerData = await GetJsonAsync(client, $"/api/v1/hosts/{attacker}/timeseries?metric=system.cpu.utilization&{range}");
        Assert.Single(attackerData.GetProperty("series").EnumerateArray());
    }

    [Fact]
    public async Task Host_list_and_detail_show_status_last_seen_and_latest_values()
    {
        var (live, key) = await _app.EnrollAsync("machine-query-live", "query-live");
        var (quiet, _) = await _app.EnrollAsync("machine-query-quiet", "query-quiet");
        using var client = await _app.CreateSignedInClientAsync();
        var at = DateTimeOffset.UtcNow.AddSeconds(-10);
        await SendAsync(client, key, Cycle("query-live", at, idle: 0.6, rxBytes: 1, memUsed: 2e9));

        // Walk every page one host at a time; both hosts appear exactly once.
        var seen = new List<JsonElement>();
        string? cursor = null;
        for (var page = 0; page < 100; page++)
        {
            var body = await GetJsonAsync(client, "/api/v1/hosts?limit=1" + (cursor is null ? "" : "&cursor=" + cursor));
            Assert.True(body.GetProperty("metrics_available").GetBoolean());
            seen.AddRange(body.GetProperty("hosts").EnumerateArray());
            var next = body.GetProperty("next_cursor");
            if (next.ValueKind == JsonValueKind.Null)
            {
                break;
            }
            cursor = next.GetString();
        }
        var ids = seen.Select(h => h.GetProperty("id").GetGuid()).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        var liveView = seen.Single(h => h.GetProperty("id").GetGuid() == live);
        var quietView = seen.Single(h => h.GetProperty("id").GetGuid() == quiet);
        Assert.Equal("online", liveView.GetProperty("status").GetString());
        Assert.Equal(0.4, liveView.GetProperty("summary").GetProperty("cpu_utilization").GetDouble(), 9);
        Assert.Equal(0.25, liveView.GetProperty("summary").GetProperty("memory_utilization").GetDouble(), 9);
        Assert.Equal("pending", quietView.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, quietView.GetProperty("summary").GetProperty("cpu_utilization").ValueKind);
        Assert.Equal(JsonValueKind.Null, quietView.GetProperty("last_seen_at").ValueKind);

        var detail = await GetJsonAsync(client, $"/api/v1/hosts/{live}");
        var host = detail.GetProperty("host");
        Assert.Equal("query-live", host.GetProperty("host_name").GetString());
        Assert.Equal("machine-query-live", host.GetProperty("machine_id").GetString());
        Assert.Equal("Test OS 1", host.GetProperty("os_description").GetString());
        Assert.Equal(1000, host.GetProperty("summary").GetProperty("uptime_seconds").GetDouble());
        Assert.True(host.GetProperty("last_seen_at").GetDateTimeOffset() >= at.AddMilliseconds(-1));

        var metrics = await GetJsonAsync(client, $"/api/v1/hosts/{live}/metrics");
        Assert.Contains(metrics.GetProperty("metrics").EnumerateArray(), m => m.GetProperty("name").GetString() == "system.network.io"
            && m.GetProperty("type").GetString() == "counter" && m.GetProperty("unit").GetString() == "By");
    }

    [Fact]
    public async Task Host_without_data_returns_an_empty_series_list_not_zeros()
    {
        var (id, _) = await _app.EnrollAsync("machine-query-empty", "query-empty");
        using var client = await _app.CreateSignedInClientAsync();
        var body = await GetJsonAsync(client, $"/api/v1/hosts/{id}/timeseries?metric=system.cpu.utilization&range=1h");
        Assert.Empty(body.GetProperty("series").EnumerateArray());
        Assert.Equal(121, body.GetProperty("timestamps").GetArrayLength());
    }

    [Theory]
    [InlineData("/api/v1/hosts/{id}/timeseries?range=1h", HttpStatusCode.BadRequest, "metric")]
    [InlineData("/api/v1/hosts/{id}/timeseries?metric=system.cpu.utilization", HttpStatusCode.BadRequest, "range")]
    [InlineData("/api/v1/hosts/{id}/timeseries?metric=bad%20name&range=1h", HttpStatusCode.BadRequest, "not a valid metric name")]
    [InlineData("/api/v1/hosts/{id}/timeseries?metric=a&metric=b&metric=c&metric=d&metric=e&metric=f&range=1h", HttpStatusCode.BadRequest, "At most 5")]
    [InlineData("/api/v1/hosts/{id}/timeseries?metric=m&group_by=a,b,c,d&range=1h", HttpStatusCode.BadRequest, "group_by")]
    [InlineData("/api/v1/hosts/{id}/timeseries?metric=m&agg=median&range=1h", HttpStatusCode.BadRequest, "agg")]
    [InlineData("/api/v1/hosts/{id}/timeseries?metric=m&range=30d", HttpStatusCode.BadRequest, "15 days")]
    [InlineData("/api/v1/hosts/00000000-0000-0000-0000-000000000001/timeseries?metric=m&range=1h", HttpStatusCode.NotFound, "Host not found")]
    [InlineData("/api/v1/hosts/not-a-guid", HttpStatusCode.NotFound, "Host not found")]
    [InlineData("/api/v1/hosts?limit=0", HttpStatusCode.BadRequest, "limit")]
    [InlineData("/api/v1/hosts?limit=201", HttpStatusCode.BadRequest, "limit")]
    [InlineData("/api/v1/hosts?cursor=%21%21", HttpStatusCode.BadRequest, "cursor")]
    public async Task Invalid_requests_get_problem_details(string url, HttpStatusCode status, string expected)
    {
        var (id, _) = await _app.EnrollAsync("machine-query-invalid");
        using var client = await _app.CreateSignedInClientAsync();
        using var resp = await client.GetAsync(url.Replace("{id}", id.ToString(), StringComparison.Ordinal), Ct);
        Assert.Equal(status, resp.StatusCode);
        Assert.Equal("application/problem+json", resp.Content.Headers.ContentType?.MediaType);
        Assert.Contains(expected, await resp.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClickHouse_down_gives_inventory_with_a_warning_and_503_for_charts()
    {
        var (id, _) = await _app.EnrollAsync("machine-query-chdown", "query-chdown");
        await using var down = new HostlightApp(db, "hostlight_query", new Uri("http://127.0.0.1:1"), migrate: false);
        using var client = await down.CreateSignedInClientAsync();

        var list = await GetJsonAsync(client, "/api/v1/hosts?limit=200");
        Assert.False(list.GetProperty("metrics_available").GetBoolean());
        Assert.Contains("ClickHouse", list.GetProperty("warnings")[0].GetString(), StringComparison.Ordinal);
        var host = list.GetProperty("hosts").EnumerateArray().Single(h => h.GetProperty("id").GetGuid() == id);
        Assert.Equal(JsonValueKind.Null, host.GetProperty("summary").ValueKind);

        using var resp = await client.GetAsync($"/api/v1/hosts/{id}/timeseries?metric=system.cpu.utilization&range=1h", Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        Assert.Equal("10", resp.Headers.RetryAfter?.ToString());
        Assert.Contains("ClickHouse", await resp.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PostgreSQL_down_gives_503_not_a_sign_out()
    {
        await using var down = new HostlightApp(db, "hostlight_query", migrate: false,
            postgresOverride: "Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x;Timeout=2");
        using var client = down.CreateClient();
        // The session cannot be checked, so the answer must be 503 (retry), never 401 (sign in again).
        client.DefaultRequestHeaders.Add("Cookie", "hostlight_session=hlst_" + new string('a', 43));
        using var resp = await client.GetAsync("/api/v1/hosts", Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        Assert.Contains("PostgreSQL", await resp.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }
}

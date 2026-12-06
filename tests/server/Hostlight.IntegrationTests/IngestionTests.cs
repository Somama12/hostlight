using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Grpc.Core;
using Grpc.Net.Client;
using Hostlight.Storage.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Metrics.V1;

namespace Hostlight.IntegrationTests;

public sealed class IngestionTests(Databases db) : IAsyncLifetime
{
    private readonly HostlightApp _app = new(db, "hostlight_ingest");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => _app.DisposeAsync();

    [Fact]
    public async Task Enrolled_agent_metrics_are_stored_in_clickhouse()
    {
        var (agentId, key) = await _app.EnrollAsync("machine-store-0001");
        using var client = _app.CreateClient();

        using var resp = await client.SendAsync(Otlp.Post(Otlp.HostRequest("store", DateTimeOffset.UtcNow, hosts: 2), key, "batch-store-1"), Ct);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("application/x-protobuf", resp.Content.Headers.ContentType?.MediaType);
        var parsed = ExportMetricsServiceResponse.Parser.ParseFrom(await resp.Content.ReadAsByteArrayAsync(Ct));
        Assert.Null(parsed.PartialSuccess);
        Assert.Equal(8, await _app.CountSamplesAsync("store")); // 2 hosts x (3 cpu modes + 1 counter)

        var series = await _app.QueryAsync("""
            SELECT metric_name, metric_type, unit, is_monotonic, labels['host.name'], labels['cpu.mode']
            FROM metric_series FINAL WHERE labels['test.case'] = 'store' ORDER BY 1, 5, 6 FORMAT TSV
            """);
        var rows = series.TrimEnd('\n').Split('\n');
        Assert.Equal(8, rows.Length);
        Assert.Equal("system.cpu.utilization\tgauge\t1\tfalse\thost-0\tidle", rows[0]);
        Assert.Equal("system.network.io\tcounter\tBy\ttrue\thost-1\t", rows[7]);
        Assert.NotEqual(Guid.Empty, agentId);
    }

    [Fact]
    public async Task Retried_batch_with_the_same_id_is_stored_once()
    {
        var (_, key) = await _app.EnrollAsync("machine-dedup-0001");
        using var client = _app.CreateClient();
        var req = Otlp.HostRequest("dedup", DateTimeOffset.UtcNow);

        for (var i = 0; i < 3; i++)
        {
            using var resp = await client.SendAsync(Otlp.Post(req, key, "batch-dedup-1"), Ct);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
        Assert.Equal(4, await _app.CountSamplesAsync("dedup"));

        // Without a batch id the body hash is the token, so an identical retry is also dropped.
        // The timestamp is fixed once: building it per attempt made the bodies differ when a
        // second boundary fell between the attempts (flaky in CI).
        var noHeaderAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        for (var i = 0; i < 2; i++)
        {
            using var resp = await client.SendAsync(Otlp.Post(Otlp.HostRequest("dedup-nohdr", noHeaderAt), key), Ct);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
        Assert.Equal(4, await _app.CountSamplesAsync("dedup-nohdr"));

        // A new batch id is new data.
        using (var resp = await client.SendAsync(Otlp.Post(req, key, "batch-dedup-2"), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
        Assert.Equal(8, await _app.CountSamplesAsync("dedup"));
    }

    [Fact]
    public async Task Invalid_points_are_reported_as_partial_success()
    {
        var (_, key) = await _app.EnrollAsync("machine-partial-001");
        using var client = _app.CreateClient();
        var req = Otlp.HostRequest("partial", DateTimeOffset.UtcNow);
        var sm = req.ResourceMetrics[0].ScopeMetrics[0];
        sm.Metrics[0].Gauge.DataPoints.Add(new NumberDataPoint { AsDouble = 1, TimeUnixNano = Otlp.Nanos(DateTimeOffset.UtcNow.AddDays(-30)) });
        var hist = new Histogram();
        hist.DataPoints.Add(new HistogramDataPoint());
        sm.Metrics.Add(new Metric { Name = "http.server.duration", Histogram = hist });

        using var resp = await client.SendAsync(Otlp.Post(req, key, "batch-partial-1"), Ct);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var parsed = ExportMetricsServiceResponse.Parser.ParseFrom(await resp.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(2, parsed.PartialSuccess.RejectedDataPoints);
        Assert.Contains("not supported yet", parsed.PartialSuccess.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(4, await _app.CountSamplesAsync("partial"));
    }

    [Fact]
    public async Task Otlp_json_is_accepted()
    {
        var (_, key) = await _app.EnrollAsync("machine-json-00001");
        using var client = _app.CreateClient();
        var json = Google.Protobuf.JsonFormatter.Default.Format(Otlp.HostRequest("json", DateTimeOffset.UtcNow));
        using var msg = new HttpRequestMessage(HttpMethod.Post, "/v1/metrics") { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        using var resp = await client.SendAsync(msg, Ct);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("application/json", resp.Content.Headers.ContentType?.MediaType);
        Assert.Equal(4, await _app.CountSamplesAsync("json"));
    }

    [Fact]
    public async Task Otlp_grpc_is_accepted_and_requires_a_key()
    {
        var (_, key) = await _app.EnrollAsync("machine-grpc-00001");
        using var channel = GrpcChannel.ForAddress(_app.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = _app.Server.CreateHandler() });
        var grpc = new MetricsService.MetricsServiceClient(channel);

        var resp = await grpc.ExportAsync(Otlp.HostRequest("grpc", DateTimeOffset.UtcNow), new Metadata { { "authorization", "Bearer " + key } }, cancellationToken: Ct);

        Assert.Null(resp.PartialSuccess);
        Assert.Equal(4, await _app.CountSamplesAsync("grpc"));
        var ex = await Assert.ThrowsAsync<RpcException>(async () => await grpc.ExportAsync(Otlp.HostRequest("grpc", DateTimeOffset.UtcNow), cancellationToken: Ct));
        Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("hlak_not-a-real-key-000000000000000000000")]
    [InlineData("garbage")]
    public async Task Requests_without_a_valid_key_are_refused(string? key)
    {
        using var client = _app.CreateClient();
        using var msg = Otlp.Post(Otlp.HostRequest("unauth", DateTimeOffset.UtcNow), key ?? "x");
        if (key is null)
        {
            msg.Headers.Authorization = null;
        }
        using var resp = await client.SendAsync(msg, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        Assert.Equal(0, await _app.CountSamplesAsync("unauth"));
    }

    [Fact]
    public async Task Bad_payloads_get_4xx()
    {
        var (_, key) = await _app.EnrollAsync("machine-bad-000001");
        using var client = _app.CreateClient();

        using var wrongType = new HttpRequestMessage(HttpMethod.Post, "/v1/metrics") { Content = new StringContent("x", System.Text.Encoding.UTF8, "text/plain") };
        wrongType.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await client.SendAsync(wrongType, Ct)).StatusCode);

        using var garbage = new HttpRequestMessage(HttpMethod.Post, "/v1/metrics") { Content = new ByteArrayContent([0xff, 0xff, 0xff]) };
        garbage.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        garbage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(garbage, Ct)).StatusCode);

        using var tooBig = new HttpRequestMessage(HttpMethod.Post, "/v1/metrics") { Content = new ByteArrayContent(new byte[9 * 1024 * 1024]) };
        tooBig.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        tooBig.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.SendAsync(tooBig, Ct)).StatusCode);
    }

    [Fact]
    public async Task Readiness_reports_both_databases()
    {
        using var client = _app.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/readyz", Ct)).StatusCode);
    }

    [Fact]
    public async Task ClickHouse_outage_returns_503_with_retry_after()
    {
        // Same PostgreSQL, but ClickHouse points at a closed port.
        await using var down = new HostlightApp(db, "hostlight_down", new Uri("http://127.0.0.1:1"), migrate: false);
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<HostlightDbContext>().Database.MigrateAsync(Ct);
        }
        var (_, key) = await _app.EnrollAsync("machine-down-00001");
        using var client = down.CreateClient();

        using var resp = await client.SendAsync(Otlp.Post(Otlp.HostRequest("down", DateTimeOffset.UtcNow), key, "batch-down-1"), Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        var retryAfter = int.Parse(resp.Headers.GetValues("Retry-After").Single(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(retryAfter, 5, 15);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/readyz", Ct)).StatusCode);
    }
}

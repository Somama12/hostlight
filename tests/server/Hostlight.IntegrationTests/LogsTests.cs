using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Hostlight.ControlPlane.Identity;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Resource.V1;

namespace Hostlight.IntegrationTests;

/// <summary>Log ingestion over OTLP, storage in ClickHouse, search, histogram, facets and live tail (ADR-018).</summary>
public sealed class LogsTests(Databases db) : IAsyncLifetime
{
    private readonly HostlightApp _app = new(db, "hostlight_logs");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => _app.DisposeAsync();

    internal sealed record Line(string Body, SeverityNumber Severity = SeverityNumber.Info, string Service = "web", string? File = "/var/log/web.log",
        DateTimeOffset? At = null, IReadOnlyDictionary<string, string>? Attrs = null);

    internal static ExportLogsServiceRequest Request(string host, params Line[] lines)
    {
        var req = new ExportLogsServiceRequest();
        foreach (var group in lines.GroupBy(l => l.Service))
        {
            var rl = new ResourceLogs { Resource = new Resource() };
            rl.Resource.Attributes.Add(Otlp.Kv("host.name", host));
            rl.Resource.Attributes.Add(Otlp.Kv("service.name", group.Key));
            var sl = new ScopeLogs { Scope = new InstrumentationScope { Name = "test" } };
            foreach (var l in group)
            {
                var at = l.At ?? DateTimeOffset.UtcNow;
                var r = new LogRecord
                {
                    TimeUnixNano = Otlp.Nanos(at) + 123,
                    ObservedTimeUnixNano = Otlp.Nanos(at) + 456,
                    SeverityNumber = l.Severity,
                    Body = new AnyValue { StringValue = l.Body },
                };
                if (l.File is not null)
                {
                    r.Attributes.Add(Otlp.Kv("log.file.path", l.File));
                }
                foreach (var (k, v) in l.Attrs ?? new Dictionary<string, string>())
                {
                    r.Attributes.Add(Otlp.Kv(k, v));
                }
                sl.LogRecords.Add(r);
            }
            rl.ScopeLogs.Add(sl);
            req.ResourceLogs.Add(rl);
        }
        return req;
    }

    internal static HttpRequestMessage Post(ExportLogsServiceRequest req, string key, string? batchId = null)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            gz.Write(req.ToByteArray());
        }
        var msg = new HttpRequestMessage(HttpMethod.Post, "/v1/logs") { Content = new ByteArrayContent(ms.ToArray()) };
        msg.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        msg.Content.Headers.ContentEncoding.Add("gzip");
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (batchId is not null)
        {
            msg.Headers.Add("X-Hostlight-Batch-Id", batchId);
        }
        return msg;
    }

    private async Task SendAsync(string key, ExportLogsServiceRequest req, string? batchId = null)
    {
        using var client = _app.CreateClient();
        using var resp = await client.SendAsync(Post(req, key, batchId), Ct);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string url)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Get, url);
        msg.Headers.Add(IdentityEndpoints.ClientHeader, "test");
        using var resp = await client.SendAsync(msg, Ct);
        var text = await resp.Content.ReadAsStringAsync(Ct);
        Assert.True(resp.IsSuccessStatusCode, $"{url}: {(int)resp.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static List<string> Bodies(JsonElement search) =>
        [.. search.GetProperty("records").EnumerateArray().Select(r => r.GetProperty("body").GetString()!)];

    private async Task<long> CountAsync(string marker) =>
        long.Parse((await _app.QueryAsync("SELECT count() FROM logs WHERE body LIKE {m:String}", new() { ["m"] = "%" + marker + "%" })).Trim(),
            System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task Records_are_stored_with_host_service_source_and_severity()
    {
        var (agentId, key) = await _app.EnrollAsync("machine-logs-store", "logs-store");
        var req = Request("logs-store",
            new Line("store-1 GET /health 200", SeverityNumber.Info, "nginx", "/var/log/nginx/access.log", Attrs: new Dictionary<string, string> { ["http.status"] = "200" }),
            new Line("store-1 disk failure", SeverityNumber.Error, "kernel", null, Attrs: new Dictionary<string, string> { ["hostlight.log.source"] = "journald" }));
        req.ResourceLogs[0].ScopeLogs[0].LogRecords[0].SeverityText = "notice";
        req.ResourceLogs[0].Resource.Attributes.Add(Otlp.Kv("hostlight.agent.id", Guid.NewGuid().ToString()));

        await SendAsync(key, req);

        var rows = await _app.QueryAsync("""
            SELECT host_id, host_name, service_name, source, severity_number, severity_text, attributes['http.status'], resource['hostlight.agent.id'],
                    toUnixTimestamp64Nano(ts) % 1000
            FROM logs WHERE body LIKE 'store-1%' ORDER BY service_name DESC FORMAT TSV
            """);
        var lines = rows.TrimEnd('\n').Split('\n');
        Assert.Equal(2, lines.Length);
        // The authenticated agent wins over a sender-supplied agent id (ADR-015 applies to logs too).
        Assert.Equal($"{agentId}\tlogs-store\tnginx\t/var/log/nginx/access.log\t9\tnotice\t200\t{agentId}\t123", lines[0]);
        Assert.Equal($"{agentId}\tlogs-store\tkernel\tjournald\t17\tERROR\t\t{agentId}\t123", lines[1]);
    }

    [Fact]
    public async Task Retried_batch_is_stored_once_and_old_records_are_reported()
    {
        var (_, key) = await _app.EnrollAsync("machine-logs-dedup");
        var req = Request("dedup", new Line("dedup-marker a"), new Line("dedup-marker b"),
            new Line("dedup-marker ancient", At: DateTimeOffset.UtcNow.AddDays(-8)));
        using var client = _app.CreateClient();
        for (var i = 0; i < 3; i++)
        {
            using var resp = await client.SendAsync(Post(req, key, "logs-batch-dedup-1"), Ct);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var parsed = ExportLogsServiceResponse.Parser.ParseFrom(await resp.Content.ReadAsByteArrayAsync(Ct));
            Assert.Equal(1, parsed.PartialSuccess.RejectedLogRecords);
            Assert.Contains("older than 7 days", parsed.PartialSuccess.ErrorMessage, StringComparison.Ordinal);
        }
        Assert.Equal(2, await CountAsync("dedup-marker"));
    }

    [Fact]
    public async Task Json_and_grpc_senders_are_accepted_and_keys_are_required()
    {
        var (_, key) = await _app.EnrollAsync("machine-logs-json");
        using var client = _app.CreateClient();
        var json = JsonFormatter.Default.Format(Request("json", new Line("json-marker hello")));
        using var msg = new HttpRequestMessage(HttpMethod.Post, "/v1/logs") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var resp = await client.SendAsync(msg, Ct);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(1, await CountAsync("json-marker"));

        using var channel = GrpcChannel.ForAddress(_app.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = _app.Server.CreateHandler() });
        var grpc = new LogsService.LogsServiceClient(channel);
        await grpc.ExportAsync(Request("grpc", new Line("grpc-marker hello")), new Metadata { { "authorization", "Bearer " + key } }, cancellationToken: Ct);
        Assert.Equal(1, await CountAsync("grpc-marker"));
        var ex = await Assert.ThrowsAsync<RpcException>(async () => await grpc.ExportAsync(Request("grpc", new Line("x")), cancellationToken: Ct));
        Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);

        using var anon = await client.SendAsync(Post(Request("anon", new Line("anon")), "hlak_wrong"), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
    }

    [Fact]
    public async Task Search_matches_terms_phrases_exclusions_fields_and_special_characters()
    {
        var (agentId, key) = await _app.EnrollAsync("machine-logs-search", "logs-search");
        var (otherId, otherKey) = await _app.EnrollAsync("machine-logs-search-2", "logs-search-2");
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-5);
        await SendAsync(key, Request("logs-search",
            new Line("srch Connection REFUSED by upstream", SeverityNumber.Error, "api", At: t0),
            new Line("srch connection reset by peer", SeverityNumber.Warn, "api", At: t0.AddSeconds(1)),
            new Line("srch xrefusedx inside a word", SeverityNumber.Info, "worker", "/var/log/worker.log", t0.AddSeconds(2)),
            new Line("srch progress 100% done_ok C:\\temp\\x", SeverityNumber.Debug, "worker", "/var/log/worker.log", t0.AddSeconds(3),
                new Dictionary<string, string> { ["systemd.unit"] = "worker.service" }),
            new Line("srch tab\there", SeverityNumber.Unspecified, "api", At: t0.AddSeconds(4))));
        await SendAsync(otherKey, Request("logs-search-2", new Line("srch refused on the other host", SeverityNumber.Fatal, "api", At: t0.AddSeconds(5))));
        using var viewer = await _app.CreateSignedInClientAsync();

        async Task<List<string>> Search(string query) => Bodies(await GetAsync(viewer, "/api/v1/logs?range=1h&" + query));

        Assert.Equal(6, (await Search("q=srch")).Count);
        Assert.Equal(["srch refused on the other host", "srch xrefusedx inside a word", "srch Connection REFUSED by upstream"], await Search("q=srch%20refused"));
        Assert.Equal(["srch Connection REFUSED by upstream"], await Search("q=" + Uri.EscapeDataString("srch \"refused by\"")));
        Assert.Equal(["srch connection reset by peer", "srch Connection REFUSED by upstream"], await Search("q=" + Uri.EscapeDataString("srch connection -peerless")));
        Assert.Equal(["srch Connection REFUSED by upstream"], await Search("q=" + Uri.EscapeDataString("srch connection -\"reset by\"")));
        Assert.Equal(["srch refused on the other host", "srch Connection REFUSED by upstream"], await Search("q=srch&level=error"));
        Assert.Equal(["srch refused on the other host", "srch Connection REFUSED by upstream"], await Search("q=" + Uri.EscapeDataString("srch level:error")));
        Assert.Equal(["srch Connection REFUSED by upstream"], await Search($"q=srch&level=error&host_id={agentId}"));
        Assert.Equal(["srch refused on the other host"], await Search("q=" + Uri.EscapeDataString("srch host:logs-search-2")));
        Assert.Equal(2, (await Search("q=srch&service=worker")).Count);
        Assert.Equal(2, (await Search("q=srch&source=" + Uri.EscapeDataString("/var/log/worker.log"))).Count);
        Assert.Equal(["srch progress 100% done_ok C:\\temp\\x"], await Search("q=" + Uri.EscapeDataString("srch @systemd.unit:worker.service")));
        Assert.Equal(5, (await Search("q=" + Uri.EscapeDataString("srch -@systemd.unit:worker.service"))).Count);
        // LIKE wildcards and backslashes are literal text, not patterns.
        Assert.Equal(["srch progress 100% done_ok C:\\temp\\x"], await Search("q=" + Uri.EscapeDataString("100%")));
        Assert.Empty(await Search("q=" + Uri.EscapeDataString("srch 1_0")));
        Assert.Equal(["srch progress 100% done_ok C:\\temp\\x"], await Search("q=" + Uri.EscapeDataString("C:\\temp\\x")));
        Assert.Equal(["srch tab\there"], await Search("q=" + Uri.EscapeDataString("tab\there")));

        var one = (await GetAsync(viewer, $"/api/v1/logs?range=1h&q=srch&host_id={otherId}")).GetProperty("records")[0];
        Assert.Equal("fatal", one.GetProperty("level").GetString());
        Assert.Equal("logs-search-2", one.GetProperty("host_name").GetString());
        Assert.Equal(otherId.ToString(), one.GetProperty("host_id").GetString());
        Assert.EndsWith("000123Z", one.GetProperty("time").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pages_follow_the_cursor_without_gaps_or_repeats()
    {
        var (_, key) = await _app.EnrollAsync("machine-logs-page");
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-10);
        // Several records share a timestamp, so the cursor needs the record id as a tie-breaker.
        var lines = Enumerable.Range(0, 25).Select(i => new Line($"page-marker {i:D2}", At: t0.AddSeconds(i / 3))).ToArray();
        await SendAsync(key, Request("page", lines));
        using var viewer = await _app.CreateSignedInClientAsync();

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await GetAsync(viewer, "/api/v1/logs?range=1h&q=page-marker&limit=10" + (cursor is null ? "" : "&cursor=" + cursor));
            seen.AddRange(Bodies(page));
            cursor = page.GetProperty("next_cursor").ValueKind == JsonValueKind.Null ? null : page.GetProperty("next_cursor").GetString();
            pages++;
        }
        while (cursor is not null && pages < 10);

        Assert.Equal(3, pages);
        Assert.Equal(25, seen.Count);
        Assert.Equal(25, seen.Distinct().Count());
        Assert.StartsWith("page-marker 2", seen[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Histogram_and_facets_count_by_level_host_service_and_source()
    {
        var (agentId, key) = await _app.EnrollAsync("machine-logs-hist", "logs-hist");
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-3);
        await SendAsync(key, Request("logs-hist",
            new Line("hist-marker 1", SeverityNumber.Error, "hist-svc", At: t0),
            new Line("hist-marker 2", SeverityNumber.Error2, "hist-svc", At: t0),
            new Line("hist-marker 3", SeverityNumber.Warn, "hist-svc", At: t0),
            new Line("hist-marker 4", SeverityNumber.Info, "hist-other", "/var/log/hist.log", t0)));
        using var viewer = await _app.CreateSignedInClientAsync();

        var h = await GetAsync(viewer, "/api/v1/logs/histogram?range=15m&q=hist-marker");
        Assert.Equal(15, h.GetProperty("step_seconds").GetInt32());
        Assert.Equal(4, h.GetProperty("total").GetInt64());
        Assert.Equal(2, h.GetProperty("counts").GetProperty("error").EnumerateArray().Sum(e => e.GetInt64()));
        Assert.Equal(1, h.GetProperty("counts").GetProperty("warn").EnumerateArray().Sum(e => e.GetInt64()));
        Assert.Equal(h.GetProperty("timestamps").GetArrayLength(), h.GetProperty("counts").GetProperty("info").GetArrayLength());

        var f = await GetAsync(viewer, "/api/v1/logs/facets?range=15m");
        var host = f.GetProperty("hosts").EnumerateArray().Single(x => x.GetProperty("value").GetString() == agentId.ToString());
        Assert.Equal("logs-hist", host.GetProperty("label").GetString());
        Assert.Equal(4, host.GetProperty("count").GetInt64());
        Assert.Contains(f.GetProperty("services").EnumerateArray(), x => x.GetProperty("value").GetString() == "hist-svc" && x.GetProperty("count").GetInt64() == 3);
        Assert.Contains(f.GetProperty("sources").EnumerateArray(), x => x.GetProperty("value").GetString() == "/var/log/hist.log");
        Assert.Contains(f.GetProperty("levels").EnumerateArray(), x => x.GetProperty("value").GetString() == "error");
    }

    [Fact]
    public async Task Live_tail_streams_matching_records_as_they_are_stored()
    {
        var (_, key) = await _app.EnrollAsync("machine-logs-tail", "logs-tail");
        using var viewer = await _app.CreateSignedInClientAsync();
        using var msg = new HttpRequestMessage(HttpMethod.Get, "/api/v1/logs/tail?q=tail-marker&level=warn");
        msg.Headers.Add(IdentityEndpoints.ClientHeader, "test");
        using var resp = await viewer.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, Ct);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("text/event-stream", resp.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(Ct));
        Assert.Equal(": connected", await reader.ReadLineAsync(Ct));

        await SendAsync(key, Request("logs-tail",
            new Line("tail-marker boom", SeverityNumber.Error),
            new Line("tail-marker fine", SeverityNumber.Info),
            new Line("unrelated", SeverityNumber.Error)));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        string? data = null;
        while (await reader.ReadLineAsync(timeout.Token) is { } line)
        {
            if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                data = line[6..];
                break;
            }
        }
        Assert.NotNull(data);
        var records = JsonDocument.Parse(data).RootElement.GetProperty("records");
        Assert.Equal(1, records.GetArrayLength());
        Assert.Equal("tail-marker boom", records[0].GetProperty("body").GetString());
        Assert.Equal("logs-tail", records[0].GetProperty("host_name").GetString());
    }

    [Fact]
    public async Task Logs_api_needs_a_session_and_validates_queries()
    {
        using var anon = _app.CreateClient();
        using var r1 = await anon.GetAsync("/api/v1/logs", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, r1.StatusCode);

        using var viewer = await _app.CreateSignedInClientAsync();

        foreach (var (url, expected) in new[]
        {
            ("/api/v1/logs?level=loud", "level"),
            ("/api/v1/logs?q=level:loud", "not a level"),
            ("/api/v1/logs?limit=1001", "limit"),
            ("/api/v1/logs?cursor=%21%21", "cursor"),
            ("/api/v1/logs?range=99d", "range"),
        })
        {
            using var msg = new HttpRequestMessage(HttpMethod.Get, url);
            msg.Headers.Add(IdentityEndpoints.ClientHeader, "test");
            using var resp = await viewer.SendAsync(msg, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            Assert.Contains(expected, await resp.Content.ReadAsStringAsync(Ct), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task ClickHouse_down_gives_503_for_ingestion_and_search()
    {
        var (_, key) = await _app.EnrollAsync("machine-logs-down");
        await using var down = new HostlightApp(db, "hostlight_logs", new Uri("http://127.0.0.1:1"), migrate: false);
        using var client = down.CreateClient();
        using var ingest = await client.SendAsync(Post(Request("down", new Line("down")), key), Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ingest.StatusCode);
        Assert.NotNull(ingest.Headers.RetryAfter);

        using var viewer = await down.CreateSignedInClientAsync();
        using var msg = new HttpRequestMessage(HttpMethod.Get, "/api/v1/logs?range=15m");
        msg.Headers.Add(IdentityEndpoints.ClientHeader, "test");
        using var search = await viewer.SendAsync(msg, Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, search.StatusCode);
        Assert.Contains("ClickHouse", await search.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Json_lines_are_searchable_by_their_fields()
    {
        var (_, key) = await _app.EnrollAsync("machine-logs-json", "logs-json");
        var marker = "jsonmark" + Guid.NewGuid().ToString("N")[..8];
        await SendAsync(key, Request("logs-json",
            new Line($$"""{"level":"error","msg":"{{marker}} payment failed","http":{"status":502},"order_id":"A-17"}""", Service: "shop"),
            new Line($$"""{"level":"info","msg":"{{marker}} payment ok","http":{"status":200},"order_id":"A-18"}""", Service: "shop")));
        using var viewer = await _app.CreateSignedInClientAsync();

        var errors = await GetAsync(viewer, $"/api/v1/logs?range=1h&q={marker}+%40http.status%3A502");
        var record = Assert.Single(errors.GetProperty("records").EnumerateArray());
        Assert.Equal($"{marker} payment failed", record.GetProperty("body").GetString());
        Assert.Equal("error", record.GetProperty("level").GetString());
        Assert.Equal(["{marker} payment ok"], Bodies(await GetAsync(viewer, $"/api/v1/logs?range=1h&q={marker}+%40order_id%3AA-18")).Select(b => b.Replace(marker, "{marker}", StringComparison.Ordinal)));
        Assert.Single(Bodies(await GetAsync(viewer, $"/api/v1/logs?range=1h&q={marker}+level%3Aerror")));
    }

    [Fact]
    public async Task Retention_setting_changes_the_table_ttl()
    {
        await using var app = new HostlightApp(db, "hostlight_logs_ttl", settings: new Dictionary<string, string> { ["Logs:RetentionDays"] = "3" });
        _ = app.CreateClient();
        var engine = await app.QueryAsync("SELECT engine_full FROM system.tables WHERE database = currentDatabase() AND name = 'logs'");
        Assert.Contains("toIntervalDay(3)", engine, StringComparison.Ordinal);
    }
}

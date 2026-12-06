using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Hostlight.ControlPlane.Identity;
using Hostlight.Domain;
using Hostlight.Server;
using Hostlight.Storage.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Hostlight.IntegrationTests;

/// <summary>Ingest keys for OpenTelemetry SDKs and Collectors: admin API, OTLP ingestion, limits and revocation.</summary>
public sealed class IngestKeyTests(Databases db) : IAsyncLifetime
{
    private readonly HostlightApp _app = new(db, "hostlight_ingest_keys");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, object? body = null)
    {
        using var msg = new HttpRequestMessage(method, url);
        msg.Headers.Add(IdentityEndpoints.ClientHeader, "test");
        if (body is not null)
        {
            msg.Content = JsonContent.Create(body);
        }
        return await client.SendAsync(msg, Ct);
    }

    private static async Task<(Guid Id, string Secret)> CreateKeyAsync(HttpClient admin, string name)
    {
        using var resp = await SendAsync(admin, HttpMethod.Post, "/api/v1/ingest-keys", new { name });
        var text = await resp.Content.ReadAsStringAsync(Ct);
        Assert.True(resp.StatusCode == HttpStatusCode.Created, text);
        Assert.Equal("no-store", resp.Headers.CacheControl?.ToString());
        var root = JsonDocument.Parse(text).RootElement;
        var secret = root.GetProperty("secret").GetString()!;
        Assert.StartsWith("hlik_", secret, StringComparison.Ordinal);
        Assert.StartsWith(root.GetProperty("key").GetProperty("key_prefix").GetString()!.TrimEnd('.', '…'), secret, StringComparison.Ordinal);
        return (root.GetProperty("key").GetProperty("id").GetGuid(), secret);
    }

    [Fact]
    public async Task Only_admins_manage_keys_and_the_secret_is_shown_once()
    {
        using var admin = await _app.CreateSignedInClientAsync(Roles.Admin);
        using var viewer = await _app.CreateSignedInClientAsync(Roles.Viewer);
        using var anon = _app.CreateClient();

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(viewer, HttpMethod.Get, "/api/v1/ingest-keys")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(viewer, HttpMethod.Post, "/api/v1/ingest-keys", new { name = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(anon, HttpMethod.Get, "/api/v1/ingest-keys")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(admin, HttpMethod.Post, "/api/v1/ingest-keys", new { name = "  " })).StatusCode);

        var (id, secret) = await CreateKeyAsync(admin, "checkout-service");

        using var list = await SendAsync(admin, HttpMethod.Get, "/api/v1/ingest-keys");
        var text = await list.Content.ReadAsStringAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        var key = JsonDocument.Parse(text).RootElement.GetProperty("keys").EnumerateArray().Single(k => k.GetProperty("id").GetGuid() == id);
        Assert.Equal("checkout-service", key.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, key.GetProperty("revoked_at").ValueKind);

        // Only the hash is stored.
        await using var scope = _app.Services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<HostlightDbContext>().IngestKeys.AsNoTracking().SingleAsync(k => k.Id == id, Ct);
        Assert.Equal(32, row.KeyHash.Length);
        Assert.DoesNotContain(secret, row.KeyDisplayPrefix, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Metrics_and_logs_are_accepted_and_a_spoofed_agent_id_is_dropped()
    {
        using var admin = await _app.CreateSignedInClientAsync(Roles.Admin);
        var (_, secret) = await CreateKeyAsync(admin, "otel-collector");
        var (realAgent, _) = await _app.EnrollAsync("machine-ingest-key-spoof", "real-host");
        using var client = _app.CreateClient();

        var metrics = Otlp.HostRequest("ingest-key-metrics", DateTimeOffset.UtcNow);
        metrics.ResourceMetrics[0].Resource.Attributes.Add(Otlp.Kv("hostlight.agent.id", realAgent.ToString()));
        using (var resp = await client.SendAsync(Otlp.Post(metrics, secret), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
        Assert.True(await _app.CountSamplesAsync("ingest-key-metrics") > 0);
        var spoofed = await _app.QueryAsync(
            "SELECT count() FROM metric_series WHERE labels['test.case'] = 'ingest-key-metrics' AND mapContains(labels, 'hostlight.agent.id')");
        Assert.Equal("0", spoofed.Trim());

        var marker = "ingest-key-log-" + Guid.NewGuid().ToString("N");
        var logs = LogsTests.Request("app-host", new LogsTests.Line(marker, Service: "checkout"));
        logs.ResourceLogs[0].Resource.Attributes.Add(Otlp.Kv("hostlight.agent.id", realAgent.ToString()));
        using (var resp = await client.SendAsync(LogsTests.Post(logs, secret), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
        var stored = await _app.QueryAsync("SELECT host_id, service_name FROM logs WHERE body = {m:String} FORMAT TSV", new() { ["m"] = marker });
        Assert.Equal("\tcheckout", stored.TrimEnd('\n'));
    }

    [Fact]
    public async Task An_ingest_key_cannot_act_as_an_agent()
    {
        using var admin = await _app.CreateSignedInClientAsync(Roles.Admin);
        var (_, secret) = await CreateKeyAsync(admin, "not-an-agent");
        using var client = _app.CreateClient();
        using var msg = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agents/heartbeat")
        {
            Content = JsonContent.Create(new { agent_version = "1.0.0", host = new { host_name = "h", machine_id = "m" } }),
        };
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(msg, Ct)).StatusCode);
    }

    [Fact]
    public async Task A_revoked_key_is_refused_at_once()
    {
        using var admin = await _app.CreateSignedInClientAsync(Roles.Admin);
        var (id, secret) = await CreateKeyAsync(admin, "short-lived");
        using var client = _app.CreateClient();
        using (var ok = await client.SendAsync(Otlp.Post(Otlp.HostRequest("ingest-key-revoke", DateTimeOffset.UtcNow), secret), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(admin, HttpMethod.Delete, $"/api/v1/ingest-keys/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(admin, HttpMethod.Delete, $"/api/v1/ingest-keys/{Guid.NewGuid()}")).StatusCode);

        using var refused = await client.SendAsync(Otlp.Post(Otlp.HostRequest("ingest-key-revoke", DateTimeOffset.UtcNow), secret), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        await using var scope = _app.Services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<HostlightDbContext>().IngestKeys.AsNoTracking().SingleAsync(k => k.Id == id, Ct);
        Assert.NotNull(row.RevokedAt);
        Assert.NotNull(row.LastUsedAt);
    }

    [Fact]
    public async Task The_cli_creates_lists_and_revokes_keys()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Assert.Equal(0, await Cli.RunAsync(["ingest-keys", "create", "cli-collector"], _app.Services, stdout, stderr));
        var secret = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Last();
        Assert.StartsWith("hlik_", secret, StringComparison.Ordinal);
        using var client = _app.CreateClient();
        using (var ok = await client.SendAsync(Otlp.Post(Otlp.HostRequest("ingest-key-cli", DateTimeOffset.UtcNow), secret), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        var list = new StringWriter();
        Assert.Equal(0, await Cli.RunAsync(["ingest-keys", "list"], _app.Services, list, stderr));
        var line = list.ToString().Split('\n').Single(l => l.Contains("cli-collector", StringComparison.Ordinal));
        Assert.Contains("active", line, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, list.ToString(), StringComparison.Ordinal);

        var id = line.Split(' ', 2)[0];
        Assert.Equal(0, await Cli.RunAsync(["ingest-keys", "revoke", id], _app.Services, new StringWriter(), stderr));
        Assert.Equal(1, await Cli.RunAsync(["ingest-keys", "revoke", "not-a-guid"], _app.Services, new StringWriter(), stderr));
        Assert.Equal(2, await Cli.RunAsync(["ingest-keys", "create", " "], _app.Services, new StringWriter(), stderr));
        using var refused = await client.SendAsync(Otlp.Post(Otlp.HostRequest("ingest-key-cli", DateTimeOffset.UtcNow), secret), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }
}

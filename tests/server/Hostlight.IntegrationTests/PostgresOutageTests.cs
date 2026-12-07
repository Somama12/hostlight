using System.Net;
using System.Net.Http.Json;
using Hostlight.ControlPlane;
using Hostlight.Domain;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Hostlight.IntegrationTests;

/// <summary>
/// Regression: during a PostgreSQL outage, ingestion answered 500 once the agent-key cache expired, the agent
/// treated that as permanent and metrics for the outage were lost. Now known keys keep working, unknown keys
/// get a retryable 503, and nothing answers 500.
/// </summary>
public sealed class PostgresOutageTests(Databases db) : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private TcpProxy _proxy = null!;
    private HostlightApp _app = null!;

    public ValueTask InitializeAsync()
    {
        var csb = new NpgsqlConnectionStringBuilder(db.Postgres.GetConnectionString());
        _proxy = new TcpProxy(csb.Host!, csb.Port);
        csb.Host = "127.0.0.1";
        csb.Port = _proxy.Port;
        csb.Timeout = 2;
        csb.Pooling = false;
        _app = new HostlightApp(db, "hostlight_pg_outage", postgresOverride: csb.ConnectionString);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _proxy.DisposeAsync();
    }

    private void ExpireShortCache(string key) =>
        _app.Services.GetRequiredService<IMemoryCache>().Remove(AgentAuthenticator.CacheKey(Secrets.Hash(key)));

    [Fact]
    public async Task Known_agent_keeps_ingesting_and_unknown_key_gets_503_while_PostgreSQL_is_down()
    {
        var (_, key) = await _app.EnrollAsync("machine-pg-outage-1", "pg-outage-1");
        var (_, otherKey) = await _app.EnrollAsync("machine-pg-outage-2", "pg-outage-2");
        using var client = _app.CreateClient();
        using (var before = await client.SendAsync(Otlp.Post(Otlp.HostRequest("pg-outage", DateTimeOffset.UtcNow.AddSeconds(-30)), key, "pg-outage-before"), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        }

        _proxy.Cut();
        try
        {
            // The 60 s cache entry has expired: the server must fall back to the last known good result.
            ExpireShortCache(key);
            using var during = await client.SendAsync(Otlp.Post(Otlp.HostRequest("pg-outage", DateTimeOffset.UtcNow), key, "pg-outage-during"), Ct);
            Assert.Equal(HttpStatusCode.OK, during.StatusCode);

            // A key never checked before the outage cannot be verified: retryable 503, not 401 and not 500.
            using var unknown = await client.SendAsync(Otlp.Post(Otlp.HostRequest("pg-outage-other", DateTimeOffset.UtcNow), otherKey, "pg-outage-other"), Ct);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unknown.StatusCode);
            Assert.NotNull(unknown.Headers.RetryAfter);

            // Heartbeats write to PostgreSQL, so they fail, but with a retryable 503.
            using var hbReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agents/heartbeat")
            {
                Content = JsonContent.Create(new { agent_version = "1.0.0-test", host = new { host_name = "pg-outage-1", machine_id = "machine-pg-outage-1", os_type = "linux" } }),
            };
            hbReq.Headers.Authorization = new("Bearer", key);
            using var hb = await client.SendAsync(hbReq, Ct);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, hb.StatusCode);
        }
        finally
        {
            _proxy.Restore();
        }

        Assert.Equal(8, await _app.CountSamplesAsync("pg-outage")); // both batches: 2 x (3 cpu modes + 1 counter)
        using var after = await client.SendAsync(Otlp.Post(Otlp.HostRequest("pg-outage-other", DateTimeOffset.UtcNow), otherKey, "pg-outage-other"), Ct);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
    }
}

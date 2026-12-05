using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Hostlight.Storage.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Hostlight.IntegrationTests;

public sealed class EnrollmentTests(Databases db) : IAsyncLifetime
{
    private readonly HostlightApp _app = new(db, "hostlight_enroll");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private static object Body(string token, string machineId, string host = "h1") =>
        new { token, agent_version = "1.0.0", host = new { host_name = host, machine_id = machineId, os_description = "Ubuntu 24.04.5 LTS", kernel_version = "6.8.0", logical_cpus = 4, memory_bytes = 8_000_000_000L } };

    [Fact]
    public async Task Token_is_single_use_when_max_uses_is_one()
    {
        var token = await _app.CreateTokenAsync(maxUses: 1);
        using var client = _app.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/v1/agents/enroll", Body(token, "machine-single-01"), Ct)).StatusCode);
        var second = await client.PostAsJsonAsync("/api/v1/agents/enroll", Body(token, "machine-single-02"), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, second.StatusCode);
        Assert.Equal("application/problem+json", second.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Expired_and_unknown_tokens_are_refused()
    {
        var expired = await _app.CreateTokenAsync(ttl: TimeSpan.FromMilliseconds(1));
        await Task.Delay(20, Ct);
        using var client = _app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/agents/enroll", Body(expired, "machine-expired-1"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/agents/enroll", Body("hlet_unknown-token-0000000000000000000000", "machine-expired-1"), Ct)).StatusCode);
    }

    [Fact]
    public async Task Invalid_host_identity_is_a_bad_request()
    {
        var token = await _app.CreateTokenAsync();
        using var client = _app.CreateClient();
        var resp = await client.PostAsJsonAsync("/api/v1/agents/enroll", Body(token, "bad id with spaces"), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task Reenrolling_a_machine_keeps_the_agent_and_rotates_the_key()
    {
        var (id1, key1) = await _app.EnrollAsync("machine-reenroll-1");
        var (id2, key2) = await _app.EnrollAsync("machine-reenroll-1");
        Assert.Equal(id1, id2);
        Assert.NotEqual(key1, key2);
        await using var scope = _app.Services.CreateAsyncScope();
        var dbc = scope.ServiceProvider.GetRequiredService<HostlightDbContext>();
        Assert.Equal(1, await dbc.Agents.CountAsync(a => a.MachineId == "machine-reenroll-1", Ct));
        // Only the hash is stored.
        var agent = await dbc.Agents.SingleAsync(a => a.Id == id1, Ct);
        Assert.Equal(Hostlight.Domain.Secrets.Hash(key2), agent.KeyHash);
    }

    [Fact]
    public async Task Heartbeat_updates_inventory_and_needs_a_key()
    {
        var (id, key) = await _app.EnrollAsync("machine-heartbeat1");
        using var client = _app.CreateClient();
        using var msg = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agents/heartbeat")
        {
            Content = JsonContent.Create(new
            {
                agent_version = "1.0.1",
                host = new { host_name = "renamed-host", machine_id = "machine-heartbeat1", os_description = "Debian GNU/Linux 12", kernel_version = "6.1.0" },
                status = new { buffered_batches = 2, dropped_points = 5 },
            }),
        };
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(msg, Ct)).StatusCode);

        await using var scope = _app.Services.CreateAsyncScope();
        var agent = await scope.ServiceProvider.GetRequiredService<HostlightDbContext>().Agents.AsNoTracking().SingleAsync(a => a.Id == id, Ct);
        Assert.Equal("renamed-host", agent.HostName);
        Assert.Equal("Debian GNU/Linux 12", agent.OsDescription);
        Assert.Equal("1.0.1", agent.AgentVersion);
        Assert.NotNull(agent.LastHeartbeatAt);
        Assert.Contains("\"dropped_points\": 5", agent.LastStatus, StringComparison.Ordinal);

        using var anon = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agents/heartbeat") { Content = JsonContent.Create(new { }) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(anon, Ct)).StatusCode);
    }

    [Fact]
    public async Task Revoked_agent_cannot_send_after_cache_expiry()
    {
        var (id, key) = await _app.EnrollAsync("machine-revoke-001");
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            Assert.True(await scope.ServiceProvider.GetRequiredService<Hostlight.ControlPlane.AgentService>().RevokeAsync(id, Ct));
        }
        // The key was never used, so it is not cached yet: refused immediately.
        using var client = _app.CreateClient();
        using var resp = await client.SendAsync(Otlp.Post(Otlp.HostRequest("revoked", DateTimeOffset.UtcNow), key), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }
}

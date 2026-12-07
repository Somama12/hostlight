using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Hostlight.ControlPlane.Identity;
using Hostlight.Domain;
using Hostlight.Storage.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Hostlight.IntegrationTests;

/// <summary>The dashboard's "Add host" dialog: enrollment tokens from the admin API, and the version endpoint.</summary>
public sealed class EnrollmentTokenApiTests(Databases db) : IAsyncLifetime
{
    private readonly HostlightApp _app = new(db, "hostlight_enroll_api");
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

    [Fact]
    public async Task Admins_create_a_token_that_enrolls_a_host_and_only_its_hash_is_stored()
    {
        using var admin = await _app.CreateSignedInClientAsync(Roles.Admin);
        using var resp = await SendAsync(admin, HttpMethod.Post, "/api/v1/enrollment-tokens", new { ttl_hours = 2, max_uses = 1, description = "web-01" });
        var text = await resp.Content.ReadAsStringAsync(Ct);
        Assert.True(resp.StatusCode == HttpStatusCode.Created, text);
        Assert.Equal("no-store", resp.Headers.CacheControl?.ToString());
        var root = JsonDocument.Parse(text).RootElement;
        var token = root.GetProperty("token").GetString()!;
        Assert.StartsWith("hlet_", token, StringComparison.Ordinal);
        Assert.Equal(1, root.GetProperty("max_uses").GetInt32());
        var expires = root.GetProperty("expires_at").GetDateTimeOffset();
        Assert.InRange(expires - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(110), TimeSpan.FromMinutes(121));

        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var dbc = scope.ServiceProvider.GetRequiredService<HostlightDbContext>();
            var row = await dbc.EnrollmentTokens.AsNoTracking().SingleAsync(t => t.Id == root.GetProperty("id").GetGuid(), Ct);
            Assert.Equal("web-01", row.Description);
            Assert.DoesNotContain(token, row.DisplayPrefix, StringComparison.Ordinal);
            Assert.True(await dbc.AuditEvents.AnyAsync(e => e.Action == AuditActions.EnrollmentTokenCreated && e.TargetId == row.Id.ToString(), Ct));
        }

        using var agent = _app.CreateClient();
        object Body(string machine) => new { token, agent_version = "0.1.0", host = new { host_name = machine, machine_id = machine, os_description = "Ubuntu 24.04", kernel_version = "6.8.0", logical_cpus = 2, memory_bytes = 4_000_000_000L } };
        Assert.Equal(HttpStatusCode.OK, (await agent.PostAsJsonAsync("/api/v1/agents/enroll", Body("machine-api-01"), Ct)).StatusCode);
        // max_uses = 1: a second host is refused.
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.PostAsJsonAsync("/api/v1/agents/enroll", Body("machine-api-02"), Ct)).StatusCode);
    }

    [Fact]
    public async Task Viewers_and_anonymous_users_cannot_create_tokens_and_bad_input_is_refused()
    {
        using var admin = await _app.CreateSignedInClientAsync(Roles.Admin);
        using var viewer = await _app.CreateSignedInClientAsync(Roles.Viewer);
        using var anon = _app.CreateClient();

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(viewer, HttpMethod.Post, "/api/v1/enrollment-tokens", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(anon, HttpMethod.Post, "/api/v1/enrollment-tokens", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(admin, HttpMethod.Post, "/api/v1/enrollment-tokens", new { ttl_hours = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(admin, HttpMethod.Post, "/api/v1/enrollment-tokens", new { ttl_hours = 24 * 31 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(admin, HttpMethod.Post, "/api/v1/enrollment-tokens", new { max_uses = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(admin, HttpMethod.Post, "/api/v1/enrollment-tokens", new { description = new string('x', 201) })).StatusCode);

        // Defaults: 24 hours, 10 uses.
        using var ok = await SendAsync(admin, HttpMethod.Post, "/api/v1/enrollment-tokens", new { });
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        Assert.Equal(10, JsonDocument.Parse(await ok.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("max_uses").GetInt32());
    }

    [Fact]
    public async Task Version_is_reported_to_signed_in_users_only()
    {
        using var viewer = await _app.CreateSignedInClientAsync(Roles.Viewer);
        using var anon = _app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(anon, HttpMethod.Get, "/api/v1/version")).StatusCode);
        using var resp = await SendAsync(viewer, HttpMethod.Get, "/api/v1/version");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var root = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(Ct)).RootElement;
        Assert.Equal(BuildVersion.Version, root.GetProperty("version").GetString());
        Assert.Equal(BuildVersion.IsRelease, root.GetProperty("release").GetBoolean());
    }
}

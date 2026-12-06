using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Hostlight.ControlPlane;
using Hostlight.ControlPlane.Identity;
using Hostlight.Domain;
using Hostlight.Server;
using Microsoft.Extensions.DependencyInjection;

namespace Hostlight.IntegrationTests;

/// <summary>Audit log: what is recorded, by whom, without secrets, and who can read it.</summary>
public sealed class AuditTests(Databases db) : IAsyncLifetime
{
    private readonly HostlightApp _app = new(db, "hostlight_audit", postgresOverride: HostlightApp.FreshPostgres(db, "hostlight_audit"));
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

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage resp, HttpStatusCode expected)
    {
        var text = await resp.Content.ReadAsStringAsync(Ct);
        Assert.True(resp.StatusCode == expected, $"{(int)resp.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<List<JsonElement>> EventsAsync(HttpClient admin, string query = "")
    {
        var page = await JsonAsync(await SendAsync(admin, HttpMethod.Get, "/api/v1/audit-events" + query), HttpStatusCode.OK);
        return [.. page.GetProperty("events").EnumerateArray()];
    }

    [Fact]
    public async Task Administrative_and_sign_in_actions_are_recorded_without_secrets()
    {
        var adminName = await _app.CreateUserAsync(Roles.Admin);
        using var admin = _app.CreateClient();
        (await HostlightApp.LoginAsync(admin, adminName, HostlightApp.Password)).EnsureSuccessStatusCode();
        using (var anon = _app.CreateClient())
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await HostlightApp.LoginAsync(anon, "Nobody-Here", "wrong password!!")).StatusCode);
        }

        var user = await JsonAsync(await SendAsync(admin, HttpMethod.Post, "/api/v1/users",
            new { user_name = "audited-viewer", password = "a long initial password", role = "viewer" }), HttpStatusCode.Created);
        var key = await JsonAsync(await SendAsync(admin, HttpMethod.Post, "/api/v1/ingest-keys", new { name = "audited-key" }), HttpStatusCode.Created);
        var secret = key.GetProperty("secret").GetString()!;
        var keyId = key.GetProperty("key").GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(admin, HttpMethod.Delete, $"/api/v1/ingest-keys/{keyId}")).StatusCode);

        var rule = await JsonAsync(await SendAsync(admin, HttpMethod.Post, "/api/v1/alerts/rules",
            new { name = "Audited swap", signal = "swap_utilization", threshold = 80, window_seconds = 300, for_seconds = 60, severity = "info" }), HttpStatusCode.Created);
        var ruleId = rule.GetProperty("id").GetString();
        await JsonAsync(await SendAsync(admin, HttpMethod.Put, $"/api/v1/alerts/rules/{ruleId}",
            new { name = "Audited swap", signal = "swap_utilization", threshold = 90, window_seconds = 300, for_seconds = 60, severity = "warning" }), HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(admin, HttpMethod.Delete, $"/api/v1/alerts/rules/{ruleId}")).StatusCode);

        const string hookUrl = "https://hooks.example.com/secret-path-123";
        var channel = await JsonAsync(await SendAsync(admin, HttpMethod.Post, "/api/v1/alerts/channels",
            new { name = "Audited hook", type = "webhook", url = hookUrl }), HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(admin, HttpMethod.Delete, $"/api/v1/alerts/channels/{channel.GetProperty("id").GetString()}")).StatusCode);

        var silence = await JsonAsync(await SendAsync(admin, HttpMethod.Post, "/api/v1/alerts/silences",
            new { duration_minutes = 30, comment = "maintenance" }), HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(admin, HttpMethod.Delete, $"/api/v1/alerts/silences/{silence.GetProperty("id").GetString()}")).StatusCode);

        // Management commands are recorded with the actor "cli".
        Assert.Equal(0, await Cli.RunAsync(["users", "reset-password", "audited-viewer"], _app.Services, new StringWriter(), new StringWriter(),
            new StringReader("another long passphrase\n")));
        Assert.Equal(0, await Cli.RunAsync(["enrollment-token", "create", "--description", "rack 4"], _app.Services, new StringWriter(), new StringWriter()));
        await _app.EnrollAsync("machine-audit-1", "audited-host");

        var events = await EventsAsync(admin, "?limit=500");
        var actions = events.Select(e => e.GetProperty("action").GetString()).Reverse().ToList();
        Assert.Equal(
            [
                AuditActions.SignedIn, AuditActions.SignInFailed, AuditActions.UserCreated, AuditActions.IngestKeyCreated, AuditActions.IngestKeyRevoked,
                AuditActions.AlertRuleCreated, AuditActions.AlertRuleUpdated, AuditActions.AlertRuleDeleted, AuditActions.ChannelCreated,
                AuditActions.ChannelDeleted, AuditActions.SilenceCreated, AuditActions.SilenceEnded, AuditActions.PasswordReset,
                AuditActions.EnrollmentTokenCreated, AuditActions.AgentEnrolled, // EnrollAsync makes its token without the CLI
            ],
            actions);

        var byAction = events.ToLookup(e => e.GetProperty("action").GetString());
        var created = byAction[AuditActions.UserCreated].Single();
        Assert.Equal(adminName, created.GetProperty("actor").GetString());
        Assert.False(string.IsNullOrEmpty(created.GetProperty("actor_user_id").GetString()));
        Assert.Equal("audited-viewer", created.GetProperty("target_name").GetString());
        Assert.Equal(user.GetProperty("id").GetString(), created.GetProperty("target_id").GetString());
        Assert.Equal("viewer", created.GetProperty("details").GetProperty("role").GetString());

        Assert.Equal("nobody-here", byAction[AuditActions.SignInFailed].Single().GetProperty("actor").GetString());
        Assert.Equal("Audited swap", byAction[AuditActions.AlertRuleDeleted].Single().GetProperty("target_name").GetString());
        Assert.Equal("Audited hook", byAction[AuditActions.ChannelDeleted].Single().GetProperty("target_name").GetString());
        Assert.Equal("cli", byAction[AuditActions.PasswordReset].Single().GetProperty("actor").GetString());
        Assert.Equal("rack 4", byAction[AuditActions.EnrollmentTokenCreated].Single().GetProperty("target_name").GetString());
        var enrolled = byAction[AuditActions.AgentEnrolled].Single();
        Assert.Equal("agent", enrolled.GetProperty("actor").GetString());
        Assert.Equal("audited-host", enrolled.GetProperty("target_name").GetString());

        var raw = (await SendAsync(admin, HttpMethod.Get, "/api/v1/audit-events?limit=500")).Content.ReadAsStringAsync(Ct);
        var all = await raw;
        Assert.DoesNotContain(secret, all, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-path-123", all, StringComparison.Ordinal);
        Assert.DoesNotContain(HostlightApp.Password, all, StringComparison.Ordinal);
        Assert.DoesNotContain("another long passphrase", all, StringComparison.Ordinal);

        // Filters and paging.
        var users = await EventsAsync(admin, "?action=user");
        Assert.Equal([AuditActions.PasswordReset, AuditActions.UserCreated], users.Select(e => e.GetProperty("action").GetString()));
        Assert.Single(await EventsAsync(admin, "?action=auth.sign_in_failed"));
        var first = await JsonAsync(await SendAsync(admin, HttpMethod.Get, "/api/v1/audit-events?limit=3"), HttpStatusCode.OK);
        Assert.Equal(3, first.GetProperty("events").GetArrayLength());
        var next = await EventsAsync(admin, $"?limit=500&cursor={first.GetProperty("next_cursor").GetString()}");
        Assert.Equal(events.Count - 3, next.Count);

        // Sign-out is recorded too.
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(admin, HttpMethod.Post, "/api/v1/auth/logout")).StatusCode);
        using var admin2 = await _app.CreateSignedInClientAsync(Roles.Admin);
        var latest = await EventsAsync(admin2, "?limit=2");
        Assert.Equal([AuditActions.SignedIn, AuditActions.SignedOut], latest.Select(e => e.GetProperty("action").GetString()));
        Assert.Equal(adminName, latest[1].GetProperty("actor").GetString());
    }

    [Fact]
    public async Task Only_admins_read_the_audit_log_and_old_entries_are_pruned()
    {
        using var viewer = await _app.CreateSignedInClientAsync(Roles.Viewer);
        using var anon = _app.CreateClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(viewer, HttpMethod.Get, "/api/v1/audit-events")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(anon, HttpMethod.Get, "/api/v1/audit-events")).StatusCode);

        await using var scope = _app.Services.CreateAsyncScope();
        var q = scope.ServiceProvider.GetRequiredService<AuditQuery>();
        Assert.True(await q.PruneAsync(DateTimeOffset.UtcNow.AddMinutes(1), Ct) >= 1);
        Assert.Empty((await q.ListAsync(null, 10, null, null, Ct)).Events);
    }
}

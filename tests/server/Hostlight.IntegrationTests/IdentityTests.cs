using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Hostlight.ControlPlane.Identity;
using Hostlight.Domain;
using Hostlight.Server;
using Microsoft.Extensions.DependencyInjection;

namespace Hostlight.IntegrationTests;

/// <summary>
/// Accounts, sessions and roles against real PostgreSQL (ADR-016). First-run tests
/// use their own empty databases, because the shared one already has users.
/// </summary>
public sealed class IdentityTests(Databases db) : IAsyncLifetime
{
    private readonly HostlightApp _app = new(db, "hostlight_identity");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string P = HostlightApp.Password;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage resp) =>
        await resp.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<JsonElement> SessionAsync(HttpClient client)
    {
        using var resp = await client.GetAsync("/api/v1/auth/session", Ct);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return await JsonAsync(resp);
    }

    private static string? SessionCookie(HttpResponseMessage resp) =>
        resp.Headers.TryGetValues("Set-Cookie", out var values) ? values.FirstOrDefault(v => v.StartsWith("hostlight_session=", StringComparison.Ordinal)) : null;

    private HttpClient ClientWithCookie(string setCookie)
    {
        var client = _app.CreateClient(new() { HandleCookies = false });
        client.DefaultRequestHeaders.Add("Cookie", setCookie.Split(';')[0]);
        return client;
    }

    [Fact]
    public async Task First_run_setup_creates_one_admin_and_signs_them_in()
    {
        await using var app = new HostlightApp(db, "hostlight_identity", postgresOverride: HostlightApp.FreshPostgres(db, "setup_flow"));
        using var client = app.CreateClient();

        var before = await SessionAsync(client);
        Assert.True(before.GetProperty("setup_required").GetBoolean());
        Assert.Equal(JsonValueKind.Null, before.GetProperty("user").ValueKind);

        using (var anon = await client.GetAsync("/api/v1/hosts", Ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
            Assert.Equal("application/problem+json", anon.Content.Headers.ContentType?.MediaType);
        }

        var body = new { setup_code = HostlightApp.SetupCodeValue, user_name = "Admin@Example.com", display_name = "Ada Admin", password = P };
        using (var noHeader = await client.PostAsJsonAsync("/api/v1/auth/setup", body, Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noHeader.StatusCode); // CSRF header required
        }
        using (var wrong = await HostlightApp.PostAsync(client, "/api/v1/auth/setup", body with { setup_code = "AAAA-BBBB-CCCC" }))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }
        using (var weak = await HostlightApp.PostAsync(client, "/api/v1/auth/setup", body with { password = "short" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
            Assert.Contains("12 characters", await weak.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }
        // Codes are accepted without dashes and in lower case, as people type them.
        using (var ok = await HostlightApp.PostAsync(client, "/api/v1/auth/setup", body with { setup_code = "test setup000" }))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            var cookie = SessionCookie(ok);
            Assert.NotNull(cookie);
            Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("path=/", cookie, StringComparison.OrdinalIgnoreCase);
            var user = (await JsonAsync(ok)).GetProperty("user");
            Assert.Equal("admin@example.com", user.GetProperty("user_name").GetString());
            Assert.Equal("admin", user.GetProperty("role").GetString());
        }

        var after = await SessionAsync(client);
        Assert.False(after.GetProperty("setup_required").GetBoolean());
        Assert.Equal("Ada Admin", after.GetProperty("user").GetProperty("display_name").GetString());
        using (var hosts = await client.GetAsync("/api/v1/hosts", Ct))
        {
            Assert.Equal(HttpStatusCode.OK, hosts.StatusCode);
        }
        using var again = await HostlightApp.PostAsync(app.CreateClient(), "/api/v1/auth/setup", body with { user_name = "second" });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.False((await SessionAsync(app.CreateClient())).GetProperty("setup_required").GetBoolean());
    }

    [Fact]
    public async Task Concurrent_setup_attempts_create_exactly_one_admin()
    {
        await using var app = new HostlightApp(db, "hostlight_identity", postgresOverride: HostlightApp.FreshPostgres(db, "setup_race"));
        _ = app.Server; // start (and migrate) before the race
        var attempts = Enumerable.Range(0, 6).Select(async i =>
        {
            using var resp = await HostlightApp.PostAsync(app.CreateClient(), "/api/v1/auth/setup",
                new { setup_code = HostlightApp.SetupCodeValue, user_name = $"admin{i}", password = P });
            return resp.StatusCode;
        });
        var codes = await Task.WhenAll(attempts);
        Assert.Single(codes, c => c == HttpStatusCode.OK);
        Assert.Equal(5, codes.Count(c => c == HttpStatusCode.Conflict));
        await using var scope = app.Services.CreateAsyncScope();
        Assert.Single(await scope.ServiceProvider.GetRequiredService<UserService>().ListAsync(Ct));
    }

    [Fact]
    public async Task Viewer_signs_in_reads_hosts_cannot_manage_users_and_signs_out_server_side()
    {
        var name = await _app.CreateUserAsync(Roles.Viewer);
        using var client = _app.CreateClient(new() { HandleCookies = false });

        using (var bad = await HostlightApp.LoginAsync(client, name, P + "x"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
            Assert.Null(SessionCookie(bad));
        }
        using (var unknown = await HostlightApp.LoginAsync(client, "nobody-here", P))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
            Assert.Contains("user name or password", await unknown.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }
        string cookie;
        using (var ok = await HostlightApp.LoginAsync(client, name.ToUpperInvariant(), P)) // user names are case-insensitive
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            cookie = SessionCookie(ok)!;
        }
        using var session = ClientWithCookie(cookie);
        Assert.Equal("viewer", (await SessionAsync(session)).GetProperty("user").GetProperty("role").GetString());
        using (var hosts = await session.GetAsync("/api/v1/hosts", Ct))
        {
            Assert.Equal(HttpStatusCode.OK, hosts.StatusCode);
        }
        using (var users = await session.GetAsync("/api/v1/users", Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, users.StatusCode);
        }
        using (var create = await HostlightApp.PostAsync(session, "/api/v1/users", new { user_name = "sneaky", password = P, role = "admin" }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
        }

        using (var logout = await HostlightApp.PostAsync(session, "/api/v1/auth/logout", new { }))
        {
            Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
            Assert.Contains("expires=Thu, 01 Jan 1970", SessionCookie(logout), StringComparison.OrdinalIgnoreCase);
        }
        // Replaying the old cookie fails: the session was revoked in the database, not just in the browser.
        using var replay = await session.GetAsync("/api/v1/hosts", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await SessionAsync(session)).GetProperty("user").ValueKind);
    }

    [Fact]
    public async Task Demo_mode_signs_visitors_in_as_a_read_only_viewer_without_a_password()
    {
        // Off by default: the session says so and the endpoint does not exist.
        using (var plain = _app.CreateClient(new() { HandleCookies = false }))
        {
            Assert.False((await SessionAsync(plain)).GetProperty("demo").GetBoolean());
            using var refused = await HostlightApp.PostAsync(plain, "/api/v1/auth/demo", new { });
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        }

        var demoName = "demo-" + Guid.NewGuid().ToString("N")[..8];
        await using var app = new HostlightApp(db, "hostlight_identity", settings: new Dictionary<string, string>
        {
            ["Demo:Enabled"] = "true",
            ["Demo:UserName"] = demoName,
        });
        using var client = app.CreateClient(new() { HandleCookies = false });
        Assert.True((await SessionAsync(client)).GetProperty("demo").GetBoolean());

        // Two visitors at once both get in, and share one viewer account.
        var tasks = Enumerable.Range(0, 2).Select(_ => HostlightApp.PostAsync(client, "/api/v1/auth/demo", new { })).ToArray();
        var responses = await Task.WhenAll(tasks);
        foreach (var r in responses)
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }
        var body = await JsonAsync(responses[0]);
        Assert.Equal("viewer", body.GetProperty("user").GetProperty("role").GetString());
        Assert.Equal(demoName, body.GetProperty("user").GetProperty("user_name").GetString());
        Assert.True(body.GetProperty("demo").GetBoolean());
        var cookie = SessionCookie(responses[0])!;
        foreach (var r in responses)
        {
            r.Dispose();
        }

        using var visitor = app.CreateClient(new() { HandleCookies = false });
        visitor.DefaultRequestHeaders.Add("Cookie", cookie.Split(';')[0]);
        using (var hosts = await visitor.GetAsync("/api/v1/hosts", Ct))
        {
            Assert.Equal(HttpStatusCode.OK, hosts.StatusCode);
        }
        using (var create = await HostlightApp.PostAsync(visitor, "/api/v1/users", new { user_name = "sneaky", password = P, role = "admin" }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
        }
        using (var rule = await HostlightApp.PostAsync(visitor, "/api/v1/alerts/rules", new { name = "x" }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, rule.StatusCode);
        }
        // Nobody knows the demo account's password, so it cannot be changed or used to sign in.
        using (var pw = await HostlightApp.PostAsync(visitor, "/api/v1/auth/password", new { current_password = "", new_password = "a brand new passphrase" }))
        {
            Assert.NotEqual(HttpStatusCode.NoContent, pw.StatusCode);
        }
        using (var guess = await HostlightApp.LoginAsync(client, demoName, "demo"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, guess.StatusCode);
        }
    }

    [Fact]
    public async Task Demo_mode_refuses_an_existing_account_that_is_not_a_viewer()
    {
        var admin = await _app.CreateUserAsync(Roles.Admin);
        await using var app = new HostlightApp(db, "hostlight_identity", settings: new Dictionary<string, string>
        {
            ["Demo:Enabled"] = "true",
            ["Demo:UserName"] = admin,
        });
        using var client = app.CreateClient(new() { HandleCookies = false });
        using var resp = await HostlightApp.PostAsync(client, "/api/v1/auth/demo", new { });
        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        Assert.Null(SessionCookie(resp));
    }

    [Fact]
    public async Task Repeated_wrong_passwords_lock_the_account_and_a_reset_unlocks_it()
    {
        var name = await _app.CreateUserAsync(Roles.Viewer);
        using var client = _app.CreateClient();
        for (var i = 0; i < 5; i++)
        {
            using var bad = await HostlightApp.LoginAsync(client, name, "wrong password " + i);
            Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
        }
        using (var locked = await HostlightApp.LoginAsync(client, name, P))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
            Assert.Contains("Account locked", await locked.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            Assert.NotNull(locked.Headers.RetryAfter);
        }

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var rc = await Cli.RunAsync(["users", "reset-password", name], _app.Services, stdout, stderr, new StringReader("a brand new passphrase\n"));
        Assert.True(rc == 0, stderr.ToString());
        using var ok = await HostlightApp.LoginAsync(client, name, "a brand new passphrase");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task Sign_in_is_rate_limited_per_client()
    {
        await using var app = new HostlightApp(db, "hostlight_identity", settings: new Dictionary<string, string> { ["Auth:RateLimitPerMinute"] = "3" });
        using var client = app.CreateClient();
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            using var resp = await HostlightApp.LoginAsync(client, "rate-limit-user", "wrong password!!");
            codes.Add(resp.StatusCode);
        }
        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests], codes);
    }

    [Fact]
    public async Task Admin_manages_users_and_deleting_a_user_ends_their_sessions()
    {
        using var admin = await _app.CreateSignedInClientAsync(Roles.Admin);
        var me = (await SessionAsync(admin)).GetProperty("user");

        using (var weak = await HostlightApp.PostAsync(admin, "/api/v1/users", new { user_name = "weak-user", password = "123", role = "viewer" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        }
        using (var badRole = await HostlightApp.PostAsync(admin, "/api/v1/users", new { user_name = "role-user", password = P, role = "root" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badRole.StatusCode);
        }
        var newName = "carol-" + Guid.NewGuid().ToString("N")[..8];
        Guid newId;
        using (var created = await HostlightApp.PostAsync(admin, "/api/v1/users", new { user_name = newName, display_name = "Carol", password = P, role = "viewer" }))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var u = await JsonAsync(created);
            Assert.False(u.TryGetProperty("password_hash", out _));
            newId = u.GetProperty("id").GetGuid();
        }
        using (var dup = await HostlightApp.PostAsync(admin, "/api/v1/users", new { user_name = newName.ToUpperInvariant(), password = P, role = "viewer" }))
        {
            Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);
        }
        using (var list = await admin.GetAsync("/api/v1/users", Ct))
        {
            var users = (await JsonAsync(list)).GetProperty("users").EnumerateArray().ToList();
            Assert.Contains(users, u => u.GetProperty("user_name").GetString() == newName && u.GetProperty("role").GetString() == "viewer");
        }

        using var carol = _app.CreateClient();
        (await HostlightApp.LoginAsync(carol, newName, P)).EnsureSuccessStatusCode();
        using (var self = await admin.DeleteAsync($"/api/v1/users/{me.GetProperty("id").GetGuid()}", Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, self.StatusCode); // no client header
        }
        using (var self = await Send(admin, HttpMethod.Delete, $"/api/v1/users/{me.GetProperty("id").GetGuid()}"))
        {
            Assert.Equal(HttpStatusCode.Conflict, self.StatusCode);
        }
        using (var del = await Send(admin, HttpMethod.Delete, $"/api/v1/users/{newId}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
        }
        using var gone = await carol.GetAsync("/api/v1/hosts", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, gone.StatusCode);
    }

    [Fact]
    public async Task Changing_a_role_ends_sessions_and_preserves_the_account_and_audit_history()
    {
        using var admin = await _app.CreateSignedInClientAsync(Roles.Admin);
        var name = await _app.CreateUserAsync(Roles.Viewer);
        using var target = _app.CreateClient();
        using var other = _app.CreateClient();
        (await HostlightApp.LoginAsync(target, name, P)).EnsureSuccessStatusCode();
        (await HostlightApp.LoginAsync(other, name, P)).EnsureSuccessStatusCode();
        var id = (await SessionAsync(target)).GetProperty("user").GetProperty("id").GetGuid();
        var adminId = (await SessionAsync(admin)).GetProperty("user").GetProperty("id").GetGuid();

        static async Task<HttpStatusCode> SetRole(HttpClient client, Guid id, string role)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/users/{id}/role") { Content = JsonContent.Create(new { role }) };
            request.Headers.Add(IdentityEndpoints.ClientHeader, "test");
            using var response = await client.SendAsync(request, Ct);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.Forbidden, await SetRole(target, id, Roles.Admin));
        Assert.Equal(HttpStatusCode.BadRequest, await SetRole(admin, id, "unknown"));
        Assert.Equal(HttpStatusCode.NotFound, await SetRole(admin, Guid.NewGuid(), Roles.Viewer));
        Assert.Equal(HttpStatusCode.Conflict, await SetRole(admin, adminId, Roles.Viewer));
        Assert.Equal(HttpStatusCode.NoContent, await SetRole(admin, id, Roles.Admin));
        Assert.Equal(HttpStatusCode.Unauthorized, (await target.GetAsync("/api/v1/users", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/v1/hosts", Ct)).StatusCode);
        (await HostlightApp.LoginAsync(target, name, P)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NoContent, await SetRole(admin, id, Roles.Admin));
        Assert.Equal(HttpStatusCode.OK, (await target.GetAsync("/api/v1/users", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, await SetRole(admin, id, Roles.Viewer));
        (await HostlightApp.LoginAsync(target, name, P)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await target.GetAsync("/api/v1/users", Ct)).StatusCode);

        using var log = await admin.GetAsync("/api/v1/audit-events?action=user.role_changed", Ct);
        var entries = (await JsonAsync(log)).GetProperty("events").EnumerateArray()
            .Where(e => e.GetProperty("target_id").GetString() == id.ToString()).ToList();
        Assert.Equal(new[] { Roles.Viewer, Roles.Admin }, entries.Select(e => e.GetProperty("details").GetProperty("role").GetString()));
    }

    [Fact]
    public async Task Changing_the_password_keeps_this_session_and_ends_the_others()
    {
        var name = await _app.CreateUserAsync(Roles.Viewer);
        using var a = _app.CreateClient();
        using var b = _app.CreateClient();
        (await HostlightApp.LoginAsync(a, name, P)).EnsureSuccessStatusCode();
        (await HostlightApp.LoginAsync(b, name, P)).EnsureSuccessStatusCode();

        using (var wrong = await HostlightApp.PostAsync(a, "/api/v1/auth/password", new { current_password = "nope nope nope", new_password = "another long passphrase" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        }
        using (var ok = await HostlightApp.PostAsync(a, "/api/v1/auth/password", new { current_password = P, new_password = "another long passphrase" }))
        {
            Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
        }
        Assert.Equal(HttpStatusCode.OK, (await a.GetAsync("/api/v1/hosts", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await b.GetAsync("/api/v1/hosts", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await HostlightApp.LoginAsync(_app.CreateClient(), name, P)).StatusCode);
    }

    [Fact]
    public async Task Idle_sessions_expire()
    {
        await using var app = new HostlightApp(db, "hostlight_identity", settings: new Dictionary<string, string> { ["Auth:SessionIdleTimeout"] = "00:00:02" });
        using var client = await app.CreateSignedInClientAsync();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/hosts", Ct)).StatusCode);
        await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/hosts", Ct)).StatusCode);
    }

    [Fact]
    public async Task Cli_creates_users_with_the_password_from_stdin()
    {
        var name = "cli-" + Guid.NewGuid().ToString("N")[..8];
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var rc = await Cli.RunAsync(["users", "create", name, "--role", "admin", "--display-name", "CLI Admin"], _app.Services, stdout, stderr,
            new StringReader(P + "\n"));
        Assert.True(rc == 0, stderr.ToString());
        Assert.Equal(2, await Cli.RunAsync(["users", "create", name + "x"], _app.Services, stdout, stderr, new StringReader("short\n")));
        Assert.Equal(1, await Cli.RunAsync(["users", "create", name], _app.Services, stdout, stderr, new StringReader(P + "\n")));

        using var client = _app.CreateClient();
        using var ok = await HostlightApp.LoginAsync(client, name, P);
        Assert.Equal("admin", (await JsonAsync(ok)).GetProperty("user").GetProperty("role").GetString());
        var list = new StringWriter();
        Assert.Equal(0, await Cli.RunAsync(["users", "list"], _app.Services, list, stderr));
        Assert.Contains(name, list.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Agent_endpoints_do_not_need_a_session()
    {
        var (_, key) = await _app.EnrollAsync("machine-identity-01");
        using var client = _app.CreateClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agents/heartbeat") { Content = JsonContent.Create(new { agent_version = "1" }) };
        req.Headers.Authorization = new("Bearer", key);
        using var resp = await client.SendAsync(req, Ct);
        Assert.Equal(HttpStatusCode.NoContent, resp.StatusCode);
    }

    private static Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string url)
    {
        var msg = new HttpRequestMessage(method, url);
        msg.Headers.Add(IdentityEndpoints.ClientHeader, "test");
        return client.SendAsync(msg);
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Hostlight.ControlPlane.Identity;
using Hostlight.Domain;

namespace Hostlight.IntegrationTests;

/// <summary>Log retention set in the web UI: validation, ClickHouse TTL, persistence across restarts, audit.</summary>
public sealed class RetentionTests(Databases db)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<JsonElement> SendAsync(HttpClient client, HttpMethod method, object? body, HttpStatusCode expected)
    {
        using var msg = new HttpRequestMessage(method, "/api/v1/settings/retention");
        msg.Headers.Add(IdentityEndpoints.ClientHeader, "test");
        if (body is not null)
        {
            msg.Content = JsonContent.Create(body);
        }
        using var resp = await client.SendAsync(msg, Ct);
        var text = await resp.Content.ReadAsStringAsync(Ct);
        Assert.True(resp.StatusCode == expected, $"{(int)resp.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<string> TtlAsync(HostlightApp app) =>
        await app.QueryAsync("SELECT engine_full FROM system.tables WHERE database = currentDatabase() AND name = 'logs'");

    [Fact]
    public async Task Admins_change_log_retention_and_it_survives_a_restart()
    {
        var pg = HostlightApp.FreshPostgres(db, "hostlight_retention");
        var config = new Dictionary<string, string> { ["Logs:RetentionDays"] = "9" };
        await using (var app = new HostlightApp(db, "hostlight_retention", postgresOverride: pg, settings: config))
        {
            using var admin = await app.CreateSignedInClientAsync(Roles.Admin);
            using var viewer = await app.CreateSignedInClientAsync(Roles.Viewer);
            await SendAsync(viewer, HttpMethod.Get, null, HttpStatusCode.Forbidden);
            await SendAsync(viewer, HttpMethod.Put, new { logs_days = 3 }, HttpStatusCode.Forbidden);

            var before = await SendAsync(admin, HttpMethod.Get, null, HttpStatusCode.OK);
            Assert.Equal(9, before.GetProperty("logs_days").GetInt32());
            Assert.Equal("config", before.GetProperty("logs_days_source").GetString());
            Assert.Equal(15, before.GetProperty("metrics_days").GetInt32());
            Assert.Equal(365, before.GetProperty("audit_days").GetInt32());
            Assert.Contains("toIntervalDay(9)", await TtlAsync(app), StringComparison.Ordinal);

            await SendAsync(admin, HttpMethod.Put, new { logs_days = 0 }, HttpStatusCode.BadRequest);
            await SendAsync(admin, HttpMethod.Put, new { logs_days = 366 }, HttpStatusCode.BadRequest);
            await SendAsync(admin, HttpMethod.Put, new { }, HttpStatusCode.BadRequest);

            var after = await SendAsync(admin, HttpMethod.Put, new { logs_days = 3 }, HttpStatusCode.OK);
            Assert.Equal(3, after.GetProperty("logs_days").GetInt32());
            Assert.Equal("ui", after.GetProperty("logs_days_source").GetString());
            Assert.False(string.IsNullOrEmpty(after.GetProperty("logs_days_updated_by").GetString()));
            Assert.Contains("toIntervalDay(3)", await TtlAsync(app), StringComparison.Ordinal);

            using var audit = new HttpRequestMessage(HttpMethod.Get, "/api/v1/audit-events?action=setting");
            var entries = (await (await admin.SendAsync(audit, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("events");
            var entry = Assert.Single(entries.EnumerateArray());
            Assert.Equal("9", entry.GetProperty("details").GetProperty("from_days").GetString());
            Assert.Equal("3", entry.GetProperty("details").GetProperty("to_days").GetString());
        }

        // A restart applies the saved value, not the configuration.
        await using (var restarted = new HostlightApp(db, "hostlight_retention", postgresOverride: pg, settings: config))
        {
            using var admin = await restarted.CreateSignedInClientAsync(Roles.Admin);
            Assert.Contains("toIntervalDay(3)", await TtlAsync(restarted), StringComparison.Ordinal);
            var view = await SendAsync(admin, HttpMethod.Get, null, HttpStatusCode.OK);
            Assert.Equal(3, view.GetProperty("logs_days").GetInt32());
            Assert.Contains(view.GetProperty("storage").EnumerateArray(), t => t.GetProperty("table").GetString() == "metric_series");
        }
    }
}

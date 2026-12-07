using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using Hostlight.Alerting;
using Hostlight.ControlPlane.Identity;
using Hostlight.Domain;
using Hostlight.Storage.Postgres;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;

namespace Hostlight.IntegrationTests;

/// <summary>A clock tests move by hand. Starts 3 hours back so every sample stays in the past.</summary>
public sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeSeconds() / 60 * 60);
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>Records notifications instead of sending them.</summary>
public sealed class RecordingSender : INotificationSender
{
    public ConcurrentQueue<(string Type, ChannelConfig Config, AlertMessage Message)> Sent { get; } = new();

    public Task SendAsync(string channelType, ChannelConfig config, AlertMessage message, CancellationToken ct)
    {
        Sent.Enqueue((channelType, config, message));
        return Task.CompletedTask;
    }
}

/// <summary>Records sends; a channel whose URL contains "slow" hangs, then fails like a timeout.</summary>
public sealed class SlowChannelSender(TimeSpan hang) : INotificationSender
{
    public ConcurrentQueue<(string Url, string Status, DateTimeOffset At)> Sent { get; } = new();

    public async Task SendAsync(string channelType, ChannelConfig config, AlertMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(message);
        if (config.Url!.Contains("slow", StringComparison.Ordinal))
        {
            await Task.Delay(hang, ct);
            throw new NotificationException("slow.example.com did not answer within 10 s.");
        }
        Sent.Enqueue((config.Url, message.Status, DateTimeOffset.UtcNow));
    }
}

/// <summary>Records sends; fails every send while <see cref="Fail"/> is set, like an endpoint that is down.</summary>
public sealed class FlakySender : INotificationSender
{
    public bool Fail { get; set; }
    public ConcurrentQueue<string> Sent { get; } = new();

    public Task SendAsync(string channelType, ChannelConfig config, AlertMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (Fail)
        {
            throw new NotificationException("Webhook answered HTTP 500.");
        }
        Sent.Enqueue(message.Status);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Alerting against real PostgreSQL and ClickHouse: rules API and roles, the state machine
/// driven through the real evaluator with data sent through OTLP, outbox delivery, silences,
/// retries, real HTTP and SMTP senders, encryption at rest, outages and leadership.
/// Each test gets its own PostgreSQL database (the migration seeds the default rules).
/// </summary>
public sealed class AlertingTests(Databases db)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HostlightApp App(Databases db, string name, TestClock? clock = null, INotificationSender? sender = null,
        Dictionary<string, string>? settings = null, Uri? clickHouse = null) =>
        new(db, "hostlight_alerts", clickHouseUrlOverride: clickHouse, migrate: clickHouse is null, postgresOverride: HostlightApp.FreshPostgres(db, "alerts_" + name), settings: settings,
            services: s =>
            {
                if (clock is not null)
                {
                    s.RemoveAll<TimeProvider>();
                    s.AddSingleton<TimeProvider>(clock);
                }
                if (sender is not null)
                {
                    s.RemoveAll<INotificationSender>();
                    s.AddSingleton(sender);
                }
            });

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, object? body = null)
    {
        var msg = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        msg.Headers.Add(IdentityEndpoints.ClientHeader, "test");
        return await client.SendAsync(msg, Ct);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage resp, HttpStatusCode expected)
    {
        var body = await resp.Content.ReadAsStringAsync(Ct);
        Assert.True(resp.StatusCode == expected, $"expected {expected}, got {resp.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string url) => await JsonAsync(await client.GetAsync(url, Ct), HttpStatusCode.OK);

    /// <summary>One agent-shaped cycle: CPU idle share, memory, one file system, uptime.</summary>
    private static ExportMetricsServiceRequest Cycle(DateTimeOffset at, double idle, double diskUtil = 0.5)
    {
        var rm = new ResourceMetrics { Resource = new Resource() };
        rm.Resource.Attributes.Add(Otlp.Kv("host.name", "alert-host"));
        var ts = Otlp.Nanos(at);
        var cpu = new Gauge();
        cpu.DataPoints.Add(new NumberDataPoint { AsDouble = idle, TimeUnixNano = ts, Attributes = { Otlp.Kv("cpu.mode", "idle") } });
        cpu.DataPoints.Add(new NumberDataPoint { AsDouble = 1 - idle, TimeUnixNano = ts, Attributes = { Otlp.Kv("cpu.mode", "user") } });
        var fs = new Gauge();
        fs.DataPoints.Add(new NumberDataPoint { AsDouble = diskUtil, TimeUnixNano = ts, Attributes = { Otlp.Kv("system.filesystem.mountpoint", "/data"), Otlp.Kv("system.device", "/dev/sdb1") } });
        var uptime = new Gauge();
        uptime.DataPoints.Add(new NumberDataPoint { AsDouble = 1000, TimeUnixNano = ts });
        var sm = new ScopeMetrics();
        sm.Metrics.Add(new Metric { Name = "system.cpu.utilization", Unit = "1", Gauge = cpu });
        sm.Metrics.Add(new Metric { Name = "system.filesystem.utilization", Unit = "1", Gauge = fs });
        sm.Metrics.Add(new Metric { Name = "system.uptime", Unit = "s", Gauge = uptime });
        rm.ScopeMetrics.Add(sm);
        var req = new ExportMetricsServiceRequest();
        req.ResourceMetrics.Add(rm);
        return req;
    }

    /// <summary>Sends one cycle every 15 s over the last <paramref name="span"/> before the clock.</summary>
    private static async Task FeedAsync(HostlightApp app, string key, TestClock clock, TimeSpan span, double idle, double diskUtil = 0.5)
    {
        using var client = app.CreateClient();
        for (var t = clock.Now - span; t < clock.Now; t += TimeSpan.FromSeconds(15))
        {
            using var resp = await client.SendAsync(Otlp.Post(Cycle(t, idle, diskUtil), key, Guid.NewGuid().ToString()), Ct);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
    }

    private static async Task HeartbeatAsync(HostlightApp app, string key)
    {
        using var client = app.CreateClient();
        using var msg = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agents/heartbeat") { Content = JsonContent.Create(new { agent_version = "1.0.0-test" }) };
        msg.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        using var resp = await client.SendAsync(msg, Ct);
        Assert.True(resp.IsSuccessStatusCode, await resp.Content.ReadAsStringAsync(Ct));
    }

    private static Task<EvaluationResult> EvaluateAsync(HostlightApp app) => app.Services.GetRequiredService<AlertEvaluator>().EvaluateOnceAsync(Ct);
    private static Task<int> DispatchAsync(HostlightApp app) => app.Services.GetRequiredService<NotificationDispatcher>().DispatchOnceAsync(Ct);

    private static async Task<T> DbAsync<T>(HostlightApp app, Func<HostlightDbContext, Task<T>> f)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await f(scope.ServiceProvider.GetRequiredService<HostlightDbContext>());
    }

    /// <summary>Turns off the seeded rules so a test sees only its own.</summary>
    private static Task<int> DisableDefaultRulesAsync(HostlightApp app) =>
        DbAsync(app, d => d.AlertRules.ExecuteUpdateAsync(s => s.SetProperty(r => r.Enabled, false), Ct));

    private static async Task<string> CreateRuleAsync(HttpClient admin, object rule)
    {
        var r = await JsonAsync(await SendAsync(admin, HttpMethod.Post, "/api/v1/alerts/rules", rule), HttpStatusCode.Created);
        return r.GetProperty("id").GetString()!;
    }

    private static async Task<string> CreateChannelAsync(HttpClient admin, object channel)
    {
        var r = await JsonAsync(await SendAsync(admin, HttpMethod.Post, "/api/v1/alerts/channels", channel), HttpStatusCode.Created);
        return r.GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task Default_rules_are_seeded_viewers_read_and_only_admins_change_rules()
    {
        await using var app = App(db, "roles");
        using var viewer = await app.CreateSignedInClientAsync(Roles.Viewer);
        using var admin = await app.CreateSignedInClientAsync(Roles.Admin);

        var rules = (await GetAsync(viewer, "/api/v1/alerts/rules")).GetProperty("rules").EnumerateArray().ToList();
        Assert.Equal(["Disk almost full", "Disk full", "High CPU usage", "High memory usage", "Host not reporting"],
            rules.Select(r => r.GetProperty("name").GetString()).ToArray());
        Assert.All(rules, r => Assert.True(r.GetProperty("enabled").GetBoolean()));
        Assert.Equal(8, (await GetAsync(viewer, "/api/v1/alerts/signals")).GetProperty("signals").GetArrayLength());

        var rule = new { name = "Swap", signal = "swap_utilization", threshold = 80, window_seconds = 300, for_seconds = 60, severity = "info" };
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(viewer, HttpMethod.Post, "/api/v1/alerts/rules", rule)).StatusCode);
        // Without the client header a change is refused even for an admin (CSRF).
        using (var noHeader = await admin.PostAsJsonAsync("/api/v1/alerts/rules", rule, Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noHeader.StatusCode);
        }
        using var anonymous = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/alerts/active", Ct)).StatusCode);

        await JsonAsync(await SendAsync(admin, HttpMethod.Post, "/api/v1/alerts/rules", rule with { }), HttpStatusCode.Created);
        await JsonAsync(await SendAsync(admin, HttpMethod.Post, "/api/v1/alerts/rules", rule), HttpStatusCode.Conflict);
        var bad = await JsonAsync(await SendAsync(admin, HttpMethod.Post, "/api/v1/alerts/rules",
            new { name = "Bad", signal = "cpu_utilization", threshold = 150 }), HttpStatusCode.BadRequest);
        Assert.Contains("between 0 and 100", bad.GetProperty("detail").GetString(), StringComparison.Ordinal);
        await JsonAsync(await SendAsync(admin, HttpMethod.Post, "/api/v1/alerts/rules",
            new { name = "Bad metric", signal = "metric", metric = "x y", threshold = 1 }), HttpStatusCode.BadRequest);
        await JsonAsync(await SendAsync(admin, HttpMethod.Post, "/api/v1/alerts/rules",
            new { name = "Bad filter", signal = "cpu_utilization", threshold = 1, filters = new Dictionary<string, string> { ["a"] = "b" } }), HttpStatusCode.BadRequest);

        var id = rules.Single(r => r.GetProperty("name").GetString() == "High CPU usage").GetProperty("id").GetString();
        var updated = await JsonAsync(await SendAsync(admin, HttpMethod.Put, $"/api/v1/alerts/rules/{id}",
            new { name = "High CPU usage", signal = "cpu_utilization", threshold = 80, window_seconds = 600, for_seconds = 300, severity = "critical", enabled = false }),
            HttpStatusCode.OK);
        Assert.False(updated.GetProperty("enabled").GetBoolean());
        Assert.Equal(80, updated.GetProperty("threshold").GetDouble());
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(viewer, HttpMethod.Delete, $"/api/v1/alerts/rules/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(admin, HttpMethod.Delete, $"/api/v1/alerts/rules/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/v1/alerts/rules/{id}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Cpu_alert_goes_pending_then_fires_once_then_resolves_with_history_and_one_notification_each()
    {
        var clock = new TestClock();
        var sender = new RecordingSender();
        await using var app = App(db, "cpu", clock, sender, new() { ["Alerting:PublicUrl"] = "https://hostlight.example.com/" });
        await DisableDefaultRulesAsync(app);
        using var admin = await app.CreateSignedInClientAsync(Roles.Admin);
        var (agentId, key) = await app.EnrollAsync("machine-alert-cpu-1", "alert-host");
        var channel = await CreateChannelAsync(admin, new { name = "Ops hook", type = "webhook", url = "https://hooks.example.com/x", send_all = false });
        var ruleId = await CreateRuleAsync(admin, new
        {
            name = "CPU busy", signal = "cpu_utilization", aggregation = "avg", window_seconds = 120, @operator = "above", threshold = 90,
            for_seconds = 60, severity = "critical", channel_ids = new[] { channel },
        });

        // 95 % busy for 2 minutes: pending, not yet firing.
        await FeedAsync(app, key, clock, TimeSpan.FromMinutes(2), idle: 0.05);
        var r1 = await EvaluateAsync(app);
        Assert.True(r1.Leader);
        var active = await GetAsync(admin, "/api/v1/alerts/active");
        var alert = Assert.Single(active.GetProperty("alerts").EnumerateArray());
        Assert.Equal("pending", alert.GetProperty("state").GetString());
        Assert.Equal(95, alert.GetProperty("value").GetDouble(), 3);
        Assert.Equal(agentId.ToString(), alert.GetProperty("host_id").GetString());
        Assert.Equal("alert-host", alert.GetProperty("host_name").GetString());
        Assert.Equal(0, await DbAsync(app, d => d.NotificationDeliveries.CountAsync(Ct)));

        // Still busy 61 s later: fires and queues one notification.
        clock.Advance(TimeSpan.FromSeconds(61));
        await FeedAsync(app, key, clock, TimeSpan.FromSeconds(61), idle: 0.05);
        var r2 = await EvaluateAsync(app);
        Assert.Equal((1, 1), (r2.Changes, r2.Notifications));
        Assert.Equal("firing", (await GetAsync(admin, "/api/v1/alerts/active")).GetProperty("alerts")[0].GetProperty("state").GetString());
        Assert.Equal(1, await DispatchAsync(app));
        var (type, config, message) = Assert.Single(sender.Sent);
        Assert.Equal("webhook", type);
        Assert.Equal("https://hooks.example.com/x", config.Url);
        Assert.Equal("firing", message.Status);
        Assert.Equal("CPU usage 95 % (above 90 %) on alert-host", message.Summary);
        Assert.Equal($"https://hostlight.example.com/hosts/{agentId}", message.Url);

        // Firing again on the next pass: no second notification (deduplication).
        clock.Advance(TimeSpan.FromSeconds(30));
        await FeedAsync(app, key, clock, TimeSpan.FromSeconds(30), idle: 0.05);
        var r3 = await EvaluateAsync(app);
        Assert.Equal((0, 0), (r3.Changes, r3.Notifications));

        // Idle again for a full window: resolved, notified, row gone.
        clock.Advance(TimeSpan.FromMinutes(3));
        await FeedAsync(app, key, clock, TimeSpan.FromMinutes(3), idle: 0.8);
        var r4 = await EvaluateAsync(app);
        Assert.Equal((1, 1), (r4.Changes, r4.Notifications));
        Assert.Equal(0, (await GetAsync(admin, "/api/v1/alerts/active")).GetProperty("alerts").GetArrayLength());
        await DispatchAsync(app);
        Assert.Equal(2, sender.Sent.Count);
        var resolved = sender.Sent.Last().Message;
        Assert.Equal("resolved", resolved.Status);
        Assert.Equal("CPU usage back to 20 % on alert-host", resolved.Summary);
        Assert.NotNull(resolved.ResolvedAt);

        var history = (await GetAsync(admin, $"/api/v1/alerts/history?rule_id={ruleId}")).GetProperty("events").EnumerateArray()
            .Select(e => $"{e.GetProperty("from_state").GetString()}>{e.GetProperty("to_state").GetString()}").ToList();
        Assert.Equal(["firing>ok", "pending>firing", "ok>pending"], history);
        var deliveries = (await GetAsync(admin, "/api/v1/alerts/deliveries")).GetProperty("deliveries").EnumerateArray().ToList();
        Assert.All(deliveries, d => Assert.Equal("sent", d.GetProperty("status").GetString()));
        Assert.Contains(deliveries, d => d.GetProperty("title").GetString() == "[RESOLVED] CPU busy on alert-host");
        var rule = await GetAsync(admin, $"/api/v1/alerts/rules/{ruleId}");
        Assert.Equal(JsonValueKind.Null, rule.GetProperty("last_error").ValueKind);
        Assert.Equal(clock.Now, rule.GetProperty("last_evaluated_at").GetDateTimeOffset());
    }

    [Fact]
    public async Task Host_not_reporting_fires_after_five_minutes_silence_holds_notifications_until_it_ends()
    {
        var clock = new TestClock();
        var sender = new RecordingSender();
        await using var app = App(db, "offline", clock, sender);
        await DbAsync(app, d => d.AlertRules.Where(r => r.Signal != Signals.HostOffline).ExecuteUpdateAsync(s => s.SetProperty(r => r.Enabled, false), Ct));
        using var admin = await app.CreateSignedInClientAsync(Roles.Admin);
        var (agentId, key) = await app.EnrollAsync("machine-alert-off-1", "alert-host");
        await CreateChannelAsync(admin, new { name = "Everything", type = "slack", url = "https://hooks.slack.com/services/T/B/X" });
        await HeartbeatAsync(app, key);
        await EvaluateAsync(app);
        Assert.Equal(0, (await GetAsync(admin, "/api/v1/alerts/active")).GetProperty("alerts").GetArrayLength());

        // Silence the host for an hour, then let it go quiet for 6 minutes.
        var silence = await JsonAsync(await SendAsync(admin, HttpMethod.Post, "/api/v1/alerts/silences",
            new { host_id = agentId, duration_minutes = 60, comment = "planned reboot" }), HttpStatusCode.Created);
        Assert.True(silence.GetProperty("active").GetBoolean());
        Assert.Equal("alert-host", silence.GetProperty("host_name").GetString());
        clock.Advance(TimeSpan.FromMinutes(6));
        var r1 = await EvaluateAsync(app);
        Assert.Equal((1, 0), (r1.Changes, r1.Notifications));
        var alert = (await GetAsync(admin, "/api/v1/alerts/active")).GetProperty("alerts")[0];
        Assert.Equal(("firing", true), (alert.GetProperty("state").GetString(), alert.GetProperty("silenced").GetBoolean()));
        Assert.Equal(360, alert.GetProperty("value").GetDouble(), 0);

        // Ending the silence sends the still-firing alert on the next pass.
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(admin, HttpMethod.Delete, $"/api/v1/alerts/silences/{silence.GetProperty("id").GetString()}")).StatusCode);
        clock.Advance(TimeSpan.FromSeconds(30));
        var r2 = await EvaluateAsync(app);
        Assert.Equal((0, 1), (r2.Changes, r2.Notifications));
        await DispatchAsync(app);
        var msg = Assert.Single(sender.Sent).Message;
        Assert.Equal("No data from alert-host for 6 min 30 s", msg.Summary);
        Assert.Equal("critical", msg.Severity);

        // The agent comes back.
        await HeartbeatAsync(app, key);
        var r3 = await EvaluateAsync(app);
        Assert.Equal((1, 1), (r3.Changes, r3.Notifications));
        await DispatchAsync(app);
        Assert.Equal("alert-host is reporting again", sender.Sent.Last().Message.Summary);
        var silences = (await GetAsync(admin, "/api/v1/alerts/silences")).GetProperty("silences");
        Assert.False(silences[0].GetProperty("active").GetBoolean());
    }

    [Fact]
    public async Task Repeat_notifications_remind_at_the_interval_and_pause_during_silences()
    {
        var clock = new TestClock();
        var sender = new RecordingSender();
        await using var app = App(db, "repeat", clock, sender);
        await DisableDefaultRulesAsync(app);
        using var admin = await app.CreateSignedInClientAsync(Roles.Admin);
        var (agentId, key) = await app.EnrollAsync("machine-alert-repeat", "repeat-host");
        await CreateChannelAsync(admin, new { name = "Everything", type = "webhook", url = "https://hooks.example.com/all" });
        var bad = await JsonAsync(await SendAsync(admin, HttpMethod.Post, "/api/v1/alerts/rules",
            new { name = "Too often", signal = "host_offline", threshold = 60, repeat_interval_seconds = 60 }), HttpStatusCode.BadRequest);
        Assert.Contains("5 minutes to 7 days", bad.GetProperty("detail").GetString(), StringComparison.Ordinal);
        var ruleId = await CreateRuleAsync(admin, new { name = "Gone quiet", signal = "host_offline", threshold = 60, severity = "critical", repeat_interval_seconds = 300 });
        Assert.Equal(300, (await GetAsync(admin, $"/api/v1/alerts/rules/{ruleId}")).GetProperty("repeat_interval_seconds").GetInt32());

        await HeartbeatAsync(app, key);
        await EvaluateAsync(app);
        async Task<List<AlertMessage>> PassAsync(TimeSpan after)
        {
            clock.Advance(after);
            var before = sender.Sent.Count;
            await EvaluateAsync(app);
            await DispatchAsync(app);
            return [.. sender.Sent.Skip(before).Select(x => x.Message)];
        }

        var first = Assert.Single(await PassAsync(TimeSpan.FromMinutes(2)));
        Assert.Equal(("firing", false), (first.Status, first.Repeat));
        Assert.Empty(await PassAsync(TimeSpan.FromMinutes(4)));
        var reminder = Assert.Single(await PassAsync(TimeSpan.FromSeconds(90)));
        Assert.Equal(("firing", true), (reminder.Status, reminder.Repeat));
        Assert.Equal("[STILL FIRING] Gone quiet on repeat-host", WebhookTitle(reminder));
        Assert.Equal(first.StartedAt, reminder.StartedAt);
        Assert.Empty(await PassAsync(TimeSpan.FromMinutes(2)));

        // No reminders while silenced; one as soon as the silence ends (the interval has passed).
        var silence = await JsonAsync(await SendAsync(admin, HttpMethod.Post, "/api/v1/alerts/silences",
            new { host_id = agentId, duration_minutes = 60, comment = "known" }), HttpStatusCode.Created);
        Assert.Empty(await PassAsync(TimeSpan.FromMinutes(10)));
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(admin, HttpMethod.Delete, $"/api/v1/alerts/silences/{silence.GetProperty("id").GetString()}")).StatusCode);
        Assert.True(Assert.Single(await PassAsync(TimeSpan.FromSeconds(30))).Repeat);

        await HeartbeatAsync(app, key);
        Assert.Equal("resolved", Assert.Single(await PassAsync(TimeSpan.FromSeconds(1))).Status);
    }

    private static string WebhookTitle(AlertMessage m) => NotificationSender.Title(m);

    [Fact]
    public async Task Log_search_rule_counts_matching_records_fires_and_resolves()
    {
        var clock = new TestClock();
        var sender = new RecordingSender();
        await using var app = App(db, "logcount", clock, sender, new() { ["Alerting:PublicUrl"] = "https://hostlight.example.com" });
        await DisableDefaultRulesAsync(app);
        using var admin = await app.CreateSignedInClientAsync(Roles.Admin);
        var (_, key) = await app.EnrollAsync("machine-alert-logs", "log-host");
        var (otherId, _) = await app.EnrollAsync("machine-alert-logs-2", "other-host");
        await CreateChannelAsync(admin, new { name = "Everything", type = "webhook", url = "https://hooks.example.com/all" });

        var bad = await JsonAsync(await SendAsync(admin, HttpMethod.Post, "/api/v1/alerts/rules",
            new { name = "Bad", signal = "log_count", query = "level:loud", threshold = 1 }), HttpStatusCode.BadRequest);
        Assert.Contains("not valid", bad.GetProperty("detail").GetString(), StringComparison.Ordinal);
        await JsonAsync(await SendAsync(admin, HttpMethod.Post, "/api/v1/alerts/rules",
            new { name = "No query", signal = "log_count", threshold = 1 }), HttpStatusCode.BadRequest);

        var ruleId = await CreateRuleAsync(admin, new
        {
            name = "Checkout errors", signal = "log_count", query = "level:error service:checkout", window_seconds = 300, threshold = 2,
            for_seconds = 0, severity = "critical",
        });
        var rule = await GetAsync(admin, $"/api/v1/alerts/rules/{ruleId}");
        Assert.Equal("level:error service:checkout", rule.GetProperty("query").GetString());
        // Same search, but only for another host: never matches.
        await CreateRuleAsync(admin, new
        {
            name = "Other host errors", signal = "log_count", query = "level:error service:checkout", window_seconds = 300, threshold = 0,
            host_ids = new[] { otherId },
        });

        async Task SendLogsAsync(int errors, int infos)
        {
            var lines = Enumerable.Range(0, errors).Select(i => new LogsTests.Line($"payment failed {i}", SeverityNumber.Error, "checkout", At: clock.Now.AddSeconds(-30)))
                .Concat(Enumerable.Range(0, infos).Select(i => new LogsTests.Line($"ok {i}", SeverityNumber.Info, "checkout", At: clock.Now.AddSeconds(-30))))
                .Append(new LogsTests.Line("unrelated failure", SeverityNumber.Error, "search", At: clock.Now.AddSeconds(-30)));
            using var client = app.CreateClient();
            using var resp = await client.SendAsync(LogsTests.Post(LogsTests.Request("log-host", [.. lines]), key), Ct);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        await SendLogsAsync(errors: 2, infos: 5);
        var r1 = await EvaluateAsync(app);
        Assert.Equal((0, 0), (r1.Changes, r1.Notifications)); // 2 is not above 2

        clock.Advance(TimeSpan.FromSeconds(30));
        await SendLogsAsync(errors: 1, infos: 0);
        var r2 = await EvaluateAsync(app);
        Assert.Equal((1, 1), (r2.Changes, r2.Notifications));
        await DispatchAsync(app);
        var firing = Assert.Single(sender.Sent).Message;
        Assert.Equal("firing", firing.Status);
        Assert.Equal("3 log records match \"level:error service:checkout\" in the last 5 min (above 2)", firing.Summary);
        Assert.Equal("https://hostlight.example.com/logs?q=level%3Aerror%20service%3Acheckout&range=15m", firing.Url);
        var active = Assert.Single((await GetAsync(admin, "/api/v1/alerts/active")).GetProperty("alerts").EnumerateArray());
        Assert.Equal(3, active.GetProperty("value").GetDouble());
        Assert.Equal(JsonValueKind.Null, active.GetProperty("host_id").ValueKind);

        // Nothing new for longer than the window: back to 0, resolved.
        clock.Advance(TimeSpan.FromMinutes(6));
        var r3 = await EvaluateAsync(app);
        Assert.Equal((1, 1), (r3.Changes, r3.Notifications));
        await DispatchAsync(app);
        var resolved = sender.Sent.Last().Message;
        Assert.Equal("resolved", resolved.Status);
        Assert.Equal("Log records matching \"level:error service:checkout\" back to 0 in the last 5 min", resolved.Summary);
    }

    [Fact]
    public async Task Disk_alert_is_per_mount_point_and_goes_to_no_data_when_the_host_stops_sending()
    {
        var clock = new TestClock();
        await using var app = App(db, "disk", clock, new RecordingSender());
        await DisableDefaultRulesAsync(app);
        using var admin = await app.CreateSignedInClientAsync(Roles.Admin);
        var (_, key) = await app.EnrollAsync("machine-alert-disk-1", "alert-host");
        await CreateRuleAsync(admin, new { name = "Data disk", signal = "disk_utilization", threshold = 90, window_seconds = 120,
            filters = new Dictionary<string, string> { ["system.filesystem.mountpoint"] = "/data" } });
        await FeedAsync(app, key, clock, TimeSpan.FromMinutes(1), idle: 0.5, diskUtil: 0.95);
        await EvaluateAsync(app);
        var alert = (await GetAsync(admin, "/api/v1/alerts/active")).GetProperty("alerts")[0];
        Assert.Equal("firing", alert.GetProperty("state").GetString());
        Assert.Equal("/data", alert.GetProperty("labels").GetProperty("mountpoint").GetString());

        clock.Advance(TimeSpan.FromMinutes(5));
        await EvaluateAsync(app);
        Assert.Equal("no_data", (await GetAsync(admin, "/api/v1/alerts/active")).GetProperty("alerts")[0].GetProperty("state").GetString());
        // Data comes back above the threshold: firing again, without a second firing notification.
        await FeedAsync(app, key, clock, TimeSpan.FromMinutes(1), idle: 0.5, diskUtil: 0.96);
        var r = await EvaluateAsync(app);
        Assert.Equal((1, 0), (r.Changes, r.Notifications));
    }

    [Fact]
    public async Task Channels_to_private_and_metadata_addresses_are_refused_unless_the_operator_allows_them()
    {
        await using var app = App(db, "ssrf", new TestClock(), settings: new() { ["Alerting:AllowedPrivateTargets"] = "10.20.0.0/16, chat.internal" });
        using var admin = await app.CreateSignedInClientAsync(Roles.Admin);
        foreach (var url in new[]
        {
            "http://127.0.0.1:9099/hook", "http://localhost/hook", "http://169.254.169.254/latest/meta-data/", "http://[::1]/x",
            "http://10.0.0.5/x", "http://192.168.1.1/x", "http://[::ffff:127.0.0.1]/x", "https://user:pw@hooks.example.com/x",
        })
        {
            using var resp = await SendAsync(admin, HttpMethod.Post, "/api/v1/alerts/channels", new { name = "Hook", type = "webhook", url });
            Assert.True(resp.StatusCode == HttpStatusCode.BadRequest, $"{url} answered {resp.StatusCode}");
        }
        // Allowed explicitly by the operator, and public names (checked again when sending).
        await CreateChannelAsync(admin, new { name = "Internal range", type = "webhook", url = "http://10.20.3.4/hook" });
        await CreateChannelAsync(admin, new { name = "Internal name", type = "webhook", url = "https://chat.internal/hook" });
        await CreateChannelAsync(admin, new { name = "Public", type = "slack", url = "https://hooks.slack.com/services/T/B/x" });
    }

    [Fact]
    public async Task Real_senders_post_webhook_slack_and_teams_payloads_and_failed_deliveries_retry_with_backoff()
    {
        var received = new ConcurrentQueue<(string Path, string Body, string? Signature)>();
        int port;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        var baseUrl = $"http://127.0.0.1:{port}";
        // Own content root: the test folder holds the server's appsettings.json with its Kestrel endpoints.
        var receiver = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = Path.GetTempPath() });
        receiver.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, port));
        await using var web = receiver.Build();
        web.MapPost("/{**path}", async (HttpContext http) =>
        {
            using var reader = new StreamReader(http.Request.Body);
            received.Enqueue((http.Request.Path, await reader.ReadToEndAsync(), http.Request.Headers[NotificationSender.SignatureHeader].FirstOrDefault()));
            return http.Request.Path.StartsWithSegments("/fail") ? Results.StatusCode(500) : Results.Ok();
        });
        await web.StartAsync(Ct);

        var clock = new TestClock();
        // The receiver is on loopback, which the SSRF protection refuses unless allowed.
        await using var app = App(db, "senders", clock, settings: new()
        {
            ["Alerting:SecretKey"] = "test-secret-key",
            ["Alerting:AllowedPrivateTargets"] = "127.0.0.1",
        });
        await DisableDefaultRulesAsync(app);
        using var admin = await app.CreateSignedInClientAsync(Roles.Admin);
        var (_, key) = await app.EnrollAsync("machine-alert-send-1", "alert-host");
        await CreateChannelAsync(admin, new { name = "Hook", type = "webhook", url = $"{baseUrl}/hook", secret = "s3cret" });
        await CreateChannelAsync(admin, new { name = "Slack", type = "slack", url = $"{baseUrl}/slack" });
        await CreateChannelAsync(admin, new { name = "Teams", type = "teams", url = $"{baseUrl}/teams" });
        var failing = await CreateChannelAsync(admin, new { name = "Broken", type = "webhook", url = $"{baseUrl}/fail" });

        // Secrets never come back from the API and are encrypted at rest.
        var list = await GetAsync(admin, "/api/v1/alerts/channels");
        Assert.True(list.GetProperty("encrypted_at_rest").GetBoolean());
        Assert.DoesNotContain("/hook", list.ToString(), StringComparison.Ordinal);
        var hook = list.GetProperty("channels").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "Hook");
        Assert.True(hook.GetProperty("has_secret").GetBoolean());
        Assert.Equal("http://127.0.0.1:" + new Uri(baseUrl).Port + "/…", hook.GetProperty("url_hint").GetString());
        var stored = await DbAsync(app, d => d.NotificationChannels.Select(c => c.Config).ToListAsync(Ct));
        Assert.All(stored, c => Assert.StartsWith("enc:v1:", c, StringComparison.Ordinal));

        // Test button: works for a good channel, reports the error for a broken one.
        var test = await JsonAsync(await SendAsync(admin, HttpMethod.Post, $"/api/v1/alerts/channels/{failing}/test"), HttpStatusCode.OK);
        Assert.False(test.GetProperty("ok").GetBoolean());
        Assert.Contains("500", test.GetProperty("error").GetString(), StringComparison.Ordinal);
        received.Clear();

        await CreateRuleAsync(admin, new { name = "CPU", signal = "cpu_utilization", threshold = 50, window_seconds = 60 });
        await FeedAsync(app, key, clock, TimeSpan.FromMinutes(1), idle: 0.1);
        Assert.Equal(4, (await EvaluateAsync(app)).Notifications);
        Assert.Equal(4, await DispatchAsync(app));

        var byPath = received.ToDictionary(r => r.Path);
        var webhook = JsonDocument.Parse(byPath["/hook"].Body).RootElement;
        Assert.Equal("firing", webhook.GetProperty("status").GetString());
        Assert.Equal(1, webhook.GetProperty("version").GetInt32());
        Assert.Equal("alert-host", webhook.GetProperty("host_name").GetString());
        Assert.Equal(NotificationSender.Sign("s3cret", byPath["/hook"].Body), byPath["/hook"].Signature);
        Assert.Contains("[FIRING] CPU on alert-host", JsonDocument.Parse(byPath["/slack"].Body).RootElement.GetProperty("text").GetString(), StringComparison.Ordinal);
        var card = JsonDocument.Parse(byPath["/teams"].Body).RootElement.GetProperty("attachments")[0];
        Assert.Equal("application/vnd.microsoft.card.adaptive", card.GetProperty("contentType").GetString());
        Assert.Equal("AdaptiveCard", card.GetProperty("content").GetProperty("type").GetString());

        // The broken channel stays pending with the error and a 30 s backoff, then retries.
        var broken = await DbAsync(app, d => d.NotificationDeliveries.SingleAsync(x => x.ChannelId == Guid.Parse(failing), Ct));
        Assert.Equal(("pending", 1), (broken.Status, broken.Attempts));
        Assert.Contains("500", broken.LastError, StringComparison.Ordinal);
        Assert.Equal(clock.Now + TimeSpan.FromSeconds(30), broken.NextAttemptAt);
        Assert.Equal(0, await DispatchAsync(app));
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(1, await DispatchAsync(app));
        broken = await DbAsync(app, d => d.NotificationDeliveries.AsNoTracking().SingleAsync(x => x.ChannelId == Guid.Parse(failing), Ct));
        Assert.Equal(2, broken.Attempts);
        Assert.Equal(clock.Now + TimeSpan.FromSeconds(60), broken.NextAttemptAt);
        var failed = (await GetAsync(admin, "/api/v1/alerts/deliveries?status=pending")).GetProperty("deliveries");
        Assert.Equal("Broken", failed[0].GetProperty("channel_name").GetString());
        await web.StopAsync(Ct);
    }

    [Fact]
    public async Task A_hanging_channel_does_not_delay_the_others_and_each_channel_keeps_firing_before_resolved()
    {
        var clock = new TestClock();
        var hang = TimeSpan.FromSeconds(3);
        var sender = new SlowChannelSender(hang);
        await using var app = App(db, "parallel", clock, sender);
        await DisableDefaultRulesAsync(app);
        using var admin = await app.CreateSignedInClientAsync(Roles.Admin);
        var (_, key) = await app.EnrollAsync("machine-alert-par-1", "alert-host");
        var slow = await CreateChannelAsync(admin, new { name = "Slow", type = "webhook", url = "https://slow.example.com/x" });
        for (var i = 0; i < 4; i++)
        {
            await CreateChannelAsync(admin, new { name = $"Fast {i}", type = "webhook", url = $"https://fast{i}.example.com/x" });
        }
        await CreateRuleAsync(admin, new { name = "CPU", signal = "cpu_utilization", threshold = 50, window_seconds = 60 });

        // Fires, then resolves before anything is dispatched: each channel has a firing and a resolved row.
        await FeedAsync(app, key, clock, TimeSpan.FromMinutes(1), idle: 0.1);
        Assert.Equal(5, (await EvaluateAsync(app)).Notifications);
        clock.Advance(TimeSpan.FromMinutes(2));
        await FeedAsync(app, key, clock, TimeSpan.FromMinutes(2), idle: 0.9);
        Assert.Equal(5, (await EvaluateAsync(app)).Notifications);

        var started = DateTimeOffset.UtcNow;
        Assert.Equal(10, await DispatchAsync(app));
        var elapsed = DateTimeOffset.UtcNow - started;

        // Fast channels were all sent while the slow one was still hanging, firing before resolved.
        Assert.Equal(8, sender.Sent.Count);
        Assert.All(sender.Sent, s => Assert.True(s.At - started < hang, $"{s.Url} sent after {s.At - started}"));
        foreach (var group in sender.Sent.GroupBy(s => s.Url))
        {
            Assert.Equal(["firing", "resolved"], group.Select(s => s.Status));
        }
        // The slow channel cost one timeout, not one per row; its second row waits for the next try.
        Assert.True(elapsed < hang * 2, $"dispatch took {elapsed}");
        var rows = await DbAsync(app, d => d.NotificationDeliveries.AsNoTracking().Where(x => x.ChannelId == Guid.Parse(slow)).OrderBy(x => x.CreatedAt).ToListAsync(Ct));
        // The row that was never tried does not use up one of its attempts.
        Assert.Equal([("pending", 1), ("pending", 0)], rows.Select(r => (r.Status, r.Attempts)));
        Assert.Contains("did not answer", rows[0].LastError, StringComparison.Ordinal);
        Assert.StartsWith("Not sent: an earlier notification to this channel failed", rows[1].LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Resolved_never_overtakes_a_firing_notification_that_is_waiting_to_be_retried()
    {
        // Regression (independent test T39): the firing notice failed and went into backoff, the alert
        // resolved, and the resolved notice was sent first, leaving the receiver showing "firing".
        var clock = new TestClock();
        var sender = new FlakySender { Fail = true };
        await using var app = App(db, "fifo", clock, sender);
        await DisableDefaultRulesAsync(app);
        using var admin = await app.CreateSignedInClientAsync(Roles.Admin);
        var (_, key) = await app.EnrollAsync("machine-alert-fifo-1", "alert-host");
        await CreateChannelAsync(admin, new { name = "Hook", type = "webhook", url = "https://hook.example.com/x" });
        await CreateRuleAsync(admin, new { name = "CPU", signal = "cpu_utilization", threshold = 50, window_seconds = 60 });

        await FeedAsync(app, key, clock, TimeSpan.FromMinutes(1), idle: 0.1);
        Assert.Equal(1, (await EvaluateAsync(app)).Notifications);
        Assert.Equal(1, await DispatchAsync(app)); // fails: retry in 30 s
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await DispatchAsync(app)); // fails again: retry in 60 s

        await FeedAsync(app, key, clock, TimeSpan.FromMinutes(2), idle: 0.9);
        Assert.Equal(1, (await EvaluateAsync(app)).Notifications); // resolved, due now
        sender.Fail = false;
        Assert.Equal(0, await DispatchAsync(app)); // must wait behind the firing notice
        Assert.Empty(sender.Sent);

        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(2, await DispatchAsync(app));
        Assert.Equal(["firing", "resolved"], sender.Sent);
    }

    [Fact]
    public async Task Email_channel_sends_through_smtp()
    {
        var mailpit = new ContainerBuilder("axllent/mailpit:v1.34.1")
            .WithPortBinding(1025, true).WithPortBinding(8025, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8025).ForPath("/livez")))
            .Build();
        await mailpit.StartAsync(Ct);
        try
        {
            await using var app = App(db, "email", settings: new()
            {
                ["Smtp:Host"] = mailpit.Hostname,
                ["Smtp:Port"] = mailpit.GetMappedPublicPort(1025).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Smtp:Security"] = "none",
                ["Smtp:From"] = "Hostlight <alerts@hostlight.test>",
            });
            using var admin = await app.CreateSignedInClientAsync(Roles.Admin);
            Assert.True((await GetAsync(admin, "/api/v1/alerts/channels")).GetProperty("email_configured").GetBoolean());
            await JsonAsync(await SendAsync(admin, HttpMethod.Post, "/api/v1/alerts/channels",
                new { name = "Bad mail", type = "email", addresses = new[] { "not an address" } }), HttpStatusCode.BadRequest);
            var id = await CreateChannelAsync(admin, new { name = "On-call", type = "email", addresses = new[] { "oncall@example.com", "ops@example.com" } });
            var test = await JsonAsync(await SendAsync(admin, HttpMethod.Post, $"/api/v1/alerts/channels/{id}/test"), HttpStatusCode.OK);
            Assert.True(test.GetProperty("ok").GetBoolean(), test.ToString());

            using var http = new HttpClient { BaseAddress = new Uri($"http://{mailpit.Hostname}:{mailpit.GetMappedPublicPort(8025)}") };
            var messages = JsonDocument.Parse(await http.GetStringAsync("/api/v1/messages", Ct)).RootElement.GetProperty("messages");
            var m = Assert.Single(messages.EnumerateArray());
            Assert.Equal("[TEST] Test notification", m.GetProperty("Subject").GetString());
            Assert.Equal(2, m.GetProperty("To").GetArrayLength());
        }
        finally
        {
            await mailpit.DisposeAsync();
        }
    }

    [Fact]
    public async Task ClickHouse_down_keeps_alert_state_and_reports_the_error_while_host_checks_use_heartbeats()
    {
        var clock = new TestClock();
        await using (var app = App(db, "chdown", clock, new RecordingSender()))
        {
            await DbAsync(app, d => d.AlertRules.Where(r => r.Signal == Signals.Memory || r.Signal == Signals.Disk)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Enabled, false), Ct));
            using var admin = await app.CreateSignedInClientAsync(Roles.Admin);
            var (_, key) = await app.EnrollAsync("machine-alert-ch-1", "alert-host");
            await CreateRuleAsync(admin, new { name = "CPU now", signal = "cpu_utilization", threshold = 50, window_seconds = 60 });
            await FeedAsync(app, key, clock, TimeSpan.FromMinutes(1), idle: 0.1);
            await HeartbeatAsync(app, key);
            await EvaluateAsync(app);
            Assert.Equal(1, (await GetAsync(admin, "/api/v1/alerts/active")).GetProperty("firing").GetInt32());
        }

        // Same PostgreSQL database, ClickHouse unreachable.
        await using var down = App(db, "chdown", clock, new RecordingSender(), clickHouse: new Uri("http://127.0.0.1:9"));
        clock.Advance(TimeSpan.FromMinutes(1));
        var r = await EvaluateAsync(down);
        Assert.Equal(2, r.Errors); // CPU now, High CPU usage
        using var viewer = await down.CreateSignedInClientAsync(Roles.Viewer);
        var active = await GetAsync(viewer, "/api/v1/alerts/active");
        Assert.Equal("firing", Assert.Single(active.GetProperty("alerts").EnumerateArray()).GetProperty("state").GetString());
        var rules = (await GetAsync(viewer, "/api/v1/alerts/rules")).GetProperty("rules").EnumerateArray().ToList();
        Assert.StartsWith("Metrics database unavailable", rules.Single(x => x.GetProperty("name").GetString() == "CPU now").GetProperty("last_error").GetString(),
            StringComparison.Ordinal);
        // Host not reporting still works from heartbeats: last one 1 minute ago, so no alert.
        Assert.Equal(JsonValueKind.Null, rules.Single(x => x.GetProperty("signal").GetString() == Signals.HostOffline).GetProperty("last_error").ValueKind);
    }

    [Fact]
    public async Task Only_the_instance_holding_the_advisory_lock_evaluates()
    {
        await using var app = App(db, "leader");
        await using (var scope = app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<HostlightDbContext>().Database.MigrateAsync(Ct);
        }
        await using var conn = new Npgsql.NpgsqlConnection(HostlightApp.FreshPostgres(db, "alerts_leader"));
        await conn.OpenAsync(Ct);
        await using var tx = await conn.BeginTransactionAsync(Ct);
        await using (var cmd = new Npgsql.NpgsqlCommand("SELECT pg_advisory_xact_lock(5218618002029835379)", conn, tx))
        {
            await cmd.ExecuteNonQueryAsync(Ct);
        }
        Assert.False((await EvaluateAsync(app)).Leader);
        await tx.RollbackAsync(Ct);
        Assert.True((await EvaluateAsync(app)).Leader);
    }
}

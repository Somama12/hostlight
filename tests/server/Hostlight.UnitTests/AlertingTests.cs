using System.Text.Json;
using Hostlight.Alerting;
using Hostlight.Query;
using Hostlight.Storage.Postgres;
using Microsoft.Extensions.Options;

namespace Hostlight.UnitTests;

public class AlertStateMachineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan For = TimeSpan.FromMinutes(5);

    private static InstanceState S(Transition t) => new(t.State, t.ActiveSince, t.FiredAt, t.StateChangedAt, t.LastNotifiedState);

    [Fact]
    public void Ok_stays_ok_without_a_breach_or_without_data()
    {
        Assert.True(StateMachine.Next(null, false, For, T0, false).IsOk);
        var t = StateMachine.Next(null, null, For, T0, false);
        Assert.True(t.IsOk);
        Assert.Null(t.Notify);
    }

    [Fact]
    public void Breach_waits_for_the_for_duration_then_fires_once_and_resolves_once()
    {
        var t1 = StateMachine.Next(null, true, For, T0, false);
        Assert.Equal((AlertStates.Pending, (string?)null), (t1.State, t1.Notify));
        var t2 = StateMachine.Next(S(t1), true, For, T0.AddMinutes(4), false);
        Assert.Equal(AlertStates.Pending, t2.State);
        Assert.Equal(T0, t2.ActiveSince);
        var t3 = StateMachine.Next(S(t2), true, For, T0.AddMinutes(5), false);
        Assert.Equal((AlertStates.Firing, AlertStates.Firing), (t3.State, t3.Notify));
        Assert.Equal(T0.AddMinutes(5), t3.FiredAt);
        var t4 = StateMachine.Next(S(t3), true, For, T0.AddMinutes(6), false);
        Assert.Equal((AlertStates.Firing, (string?)null), (t4.State, t4.Notify));
        Assert.Equal(T0.AddMinutes(5), t4.StateChangedAt);
        var t5 = StateMachine.Next(S(t4), false, For, T0.AddMinutes(7), false);
        Assert.Equal((AlertStates.Ok, "resolved"), (t5.State, t5.Notify));
    }

    [Fact]
    public void Zero_for_fires_at_once()
    {
        var t = StateMachine.Next(null, true, TimeSpan.Zero, T0, false);
        Assert.Equal((AlertStates.Firing, AlertStates.Firing), (t.State, t.Notify));
    }

    [Fact]
    public void Pending_that_clears_or_loses_data_goes_back_to_ok_silently()
    {
        var p = StateMachine.Next(null, true, For, T0, false);
        Assert.Equal((AlertStates.Ok, (string?)null), (StateMachine.Next(S(p), false, For, T0.AddMinutes(1), false) is var a ? (a.State, a.Notify) : default));
        Assert.Equal((AlertStates.Ok, (string?)null), (StateMachine.Next(S(p), null, For, T0.AddMinutes(1), false) is var b ? (b.State, b.Notify) : default));
        // A new breach after clearing starts the pending timer again.
        var again = StateMachine.Next(null, true, For, T0.AddMinutes(2), false);
        Assert.Equal(T0.AddMinutes(2), again.ActiveSince);
    }

    [Fact]
    public void Firing_without_data_becomes_no_data_keeps_its_notification_and_expires_after_a_day()
    {
        var f = StateMachine.Next(null, true, TimeSpan.Zero, T0, false);
        var nd = StateMachine.Next(S(f), null, For, T0.AddMinutes(1), false);
        Assert.Equal((AlertStates.NoData, (string?)null), (nd.State, nd.Notify));
        // Data returns above the threshold: firing again, not notified twice.
        var back = StateMachine.Next(S(nd), true, For, T0.AddMinutes(2), false);
        Assert.Equal((AlertStates.Firing, (string?)null), (back.State, back.Notify));
        Assert.Equal(T0, back.FiredAt);
        var nd2 = StateMachine.Next(S(nd), null, For, T0.AddMinutes(1).Add(StateMachine.NoDataExpiry).AddSeconds(-1), false);
        Assert.Equal(AlertStates.NoData, nd2.State);
        var expired = StateMachine.Next(S(nd), null, For, T0.AddMinutes(1).Add(StateMachine.NoDataExpiry), false);
        Assert.Equal((AlertStates.Ok, "resolved"), (expired.State, expired.Notify));
    }

    [Fact]
    public void Silenced_firing_is_not_notified_until_the_silence_ends_and_then_resolves_normally()
    {
        var f = StateMachine.Next(null, true, TimeSpan.Zero, T0, silenced: true);
        Assert.Equal((AlertStates.Firing, (string?)null, (string?)null), (f.State, f.Notify, f.LastNotifiedState));
        // Resolving while never notified sends nothing.
        Assert.Null(StateMachine.Next(S(f), false, For, T0.AddMinutes(1), true).Notify);
        Assert.Null(StateMachine.Next(S(f), false, For, T0.AddMinutes(1), false).Notify);
        // Silence ends while still firing: notified now.
        var later = StateMachine.Next(S(f), true, For, T0.AddMinutes(2), silenced: false);
        Assert.Equal(AlertStates.Firing, later.Notify);
        // Resolved is sent even if a silence starts afterwards: the receiver knows the alert.
        Assert.Equal("resolved", StateMachine.Next(S(later), false, For, T0.AddMinutes(3), silenced: true).Notify);
    }
}

public class AlertSignalTests
{
    private static readonly Guid A = Guid.Parse("0193a5a0-0000-7000-8000-00000000000a");
    private static readonly Guid B = Guid.Parse("0193a5a0-0000-7000-8000-00000000000b");
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private static readonly Dictionary<Guid, AlertHost> Hosts = new()
    {
        [A] = new AlertHost(A, "web-1", T0.AddSeconds(-30)),
        [B] = new AlertHost(B, "db-1", null),
    };

    private static WindowStats W(Guid agent, double avg, double min, double max, double last, int ageSeconds = 0, Dictionary<string, string>? labels = null) =>
        new(agent.ToString(), labels ?? new Dictionary<string, string> { [ClickHouseMetricStore.AgentLabel] = agent.ToString() }, "gauge", avg, min, max, last,
            T0.AddSeconds(-ageSeconds), 10);

    [Theory]
    [InlineData("avg", 70)]
    [InlineData("max", 90)] // max busy = 1 - min idle
    [InlineData("min", 50)]
    [InlineData("last", 80)]
    public void Cpu_is_one_minus_idle_with_min_and_max_swapped(string agg, double expected)
    {
        var v = Assert.Single(SignalReader.Cpu([W(A, avg: 0.3, min: 0.1, max: 0.5, last: 0.2)], agg, Hosts));
        Assert.Equal(expected, v.Value, 6);
        Assert.Equal(A.ToString(), v.Key);
        Assert.Equal("web-1", v.Labels[SignalReader.HostNameLabel]);
    }

    [Fact]
    public void Series_of_unknown_or_revoked_hosts_are_ignored_and_the_newest_series_of_a_renamed_host_wins()
    {
        var unknown = Guid.NewGuid();
        var values = SignalReader.Cpu([W(unknown, 0, 0, 0, 0), W(A, 0.9, 0.9, 0.9, 0.9, ageSeconds: 300), W(A, 0.2, 0.2, 0.2, 0.2, ageSeconds: 5)], "avg", Hosts).ToList();
        Assert.Equal(80, Assert.Single(values).Value, 6);
    }

    [Fact]
    public void Memory_and_load_divide_by_the_latest_total()
    {
        Assert.Equal(25, Assert.Single(SignalReader.Ratio([W(A, 2e9, 1e9, 3e9, 2e9)], [W(A, 8e9, 8e9, 8e9, 8e9)], "avg", Hosts)).Value, 6);
        Assert.Equal(1.5, Assert.Single(SignalReader.LoadPerCpu([W(A, 6, 1, 8, 4)], [W(A, 4, 4, 4, 4)], "avg", Hosts)).Value, 6);
        Assert.Empty(SignalReader.Ratio([W(A, 1, 1, 1, 1)], [], "avg", Hosts)); // no total, no value
    }

    [Fact]
    public void Swap_skips_hosts_without_swap()
    {
        Assert.Empty(SignalReader.Swap([W(A, 0, 0, 0, 0)], [W(A, 0, 0, 0, 0)], "avg", Hosts));
        Assert.Equal(50, Assert.Single(SignalReader.Swap([W(A, 1, 1, 1, 1)], [W(A, 1, 1, 1, 1)], "avg", Hosts)).Value, 6);
    }

    [Fact]
    public void Disk_has_one_instance_per_mount_point()
    {
        Dictionary<string, string> L(string mount) => new() { [ClickHouseMetricStore.AgentLabel] = A.ToString(), [Signals.MountpointLabel] = mount };
        var values = SignalReader.Disk([W(A, 0.5, 0.5, 0.5, 0.91, labels: L("/")), W(A, 0.2, 0.2, 0.2, 0.2, labels: L("/data"))], "last", Hosts)
            .OrderBy(v => v.Key, StringComparer.Ordinal).ToList();
        Assert.Equal(2, values.Count);
        Assert.Equal($"{A}|mountpoint=/", values[0].Key);
        Assert.Equal(91, values[0].Value, 6);
        Assert.Equal("/data", values[1].Labels[SignalReader.MountpointLabel]);
    }

    [Fact]
    public void Host_offline_uses_the_newer_of_heartbeat_and_last_sample_and_skips_hosts_never_seen()
    {
        var v = Assert.Single(SignalReader.HostOffline(Hosts, new Dictionary<string, DateTimeOffset> { [A.ToString()] = T0.AddSeconds(-10) }, T0));
        Assert.Equal(10, v.Value, 6);
        Assert.Equal(30, Assert.Single(SignalReader.HostOffline(Hosts, new Dictionary<string, DateTimeOffset>(), T0)).Value, 6);
    }

    [Fact]
    public void Custom_metric_has_one_instance_per_series_keyed_by_its_labels()
    {
        var labels = new Dictionary<string, string> { [ClickHouseMetricStore.AgentLabel] = A.ToString(), ["queue"] = "mail", ["host.name"] = "web-1" };
        var v = Assert.Single(SignalReader.Custom([W(A, 5, 1, 9, 7, labels: labels)], "max", Hosts));
        Assert.Equal(9, v.Value);
        Assert.Equal($"{A}|host.name=web-1,queue=mail", v.Key);
        Assert.Equal("mail", v.Labels["queue"]);
    }

    [Fact]
    public void Scope_limits_rules_to_selected_hosts()
    {
        var rule = new AlertRule { TenantId = "default", Name = "x", Severity = "warning", Signal = "cpu_utilization", Aggregation = "avg", Operator = "above" };
        Assert.True(SignalReader.InScope(rule, A));
        rule.HostIds = [B];
        Assert.False(SignalReader.InScope(rule, A));
        Assert.False(SignalReader.InScope(rule, null));
        Assert.True(SignalReader.InScope(rule, B));
    }

    [Theory]
    [InlineData("above", 91, 90, true)]
    [InlineData("above", 90, 90, false)]
    [InlineData("below", 9, 10, true)]
    [InlineData("below", 10, 10, false)]
    public void Operators_are_strict(string op, double value, double threshold, bool breached) =>
        Assert.Equal(breached, Operators.Breached(op, value, threshold));

    [Theory]
    [InlineData("percent", 95.24, "95.2 %")]
    [InlineData("seconds", 42, "42 s")]
    [InlineData("seconds", 300, "5 min")]
    [InlineData("seconds", 390, "6 min 30 s")]
    [InlineData("seconds", 7260, "2 h 1 min")]
    [InlineData("ratio", 2.345, "2.35")]
    [InlineData("value", 12345678, "1.23457E+07")]
    public void Units_format_for_people(string unit, double value, string expected) => Assert.Equal(expected, Units.Format(unit, value));
}

public class AlertNotificationTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private static AlertRule Rule(string signal, double threshold) => new()
    {
        Id = Guid.NewGuid(), TenantId = "default", Name = "Rule", Severity = "critical", Signal = signal, Aggregation = "avg", Operator = "above",
        Threshold = threshold,
    };

    private static readonly Dictionary<string, string> Web1 = new() { [SignalReader.HostNameLabel] = "web-1" };

    [Fact]
    public void Messages_read_well_for_firing_resolved_disks_and_offline_hosts()
    {
        var id = Guid.NewGuid();
        Assert.Equal("CPU usage 95.2 % (above 90 %) on web-1",
            AlertEvaluator.BuildMessage(Rule(Signals.Cpu, 90), Signals.Find(Signals.Cpu)!, "firing", Web1, id, 95.21, T0, T0, false, null).Summary);
        var resolved = AlertEvaluator.BuildMessage(Rule(Signals.Cpu, 90), Signals.Find(Signals.Cpu)!, "resolved", Web1, id, 12, T0, T0.AddMinutes(9), false,
            "https://h.example/");
        Assert.Equal("CPU usage back to 12 % on web-1", resolved.Summary);
        Assert.Equal($"https://h.example/hosts/{id}", resolved.Url);
        Assert.Equal(T0.AddMinutes(9), resolved.ResolvedAt);
        var disk = new Dictionary<string, string>(Web1) { [SignalReader.MountpointLabel] = "/var" };
        Assert.Equal("Disk usage 97 % (above 90 %) on web-1 (/var)",
            AlertEvaluator.BuildMessage(Rule(Signals.Disk, 90), Signals.Find(Signals.Disk)!, "firing", disk, id, 97, T0, T0, false, null).Summary);
        Assert.Equal("No data from web-1 for 6 min",
            AlertEvaluator.BuildMessage(Rule(Signals.HostOffline, 300), Signals.Find(Signals.HostOffline)!, "firing", Web1, id, 360, T0, T0, false, null).Summary);
        Assert.Equal("Disk usage: no data for 24 h on web-1 (/var), alert closed",
            AlertEvaluator.BuildMessage(Rule(Signals.Disk, 90), Signals.Find(Signals.Disk)!, "resolved", disk, id, 97, T0, T0, true, null).Summary);
    }

    private static AlertMessage Msg(string status = "firing") => new()
    {
        Status = status, RuleName = "High <CPU> & co", Severity = "critical", Summary = "CPU usage 95 % (above 90 %) on web-1", HostName = "web-1",
        Threshold = 90, StartedAt = T0, Url = "https://h.example/hosts/x", SentAt = T0,
    };

    [Fact]
    public void Slack_payload_escapes_markup_and_links_back()
    {
        var root = JsonDocument.Parse(NotificationSender.SlackPayload(Msg())).RootElement;
        Assert.StartsWith("🔴 [FIRING] High <CPU> & co on web-1", root.GetProperty("text").GetString(), StringComparison.Ordinal);
        var block = root.GetProperty("blocks")[0].GetProperty("text").GetProperty("text").GetString()!;
        Assert.Contains("High &lt;CPU&gt; &amp; co", block, StringComparison.Ordinal);
        Assert.Contains("<https://h.example/hosts/x|Open in Hostlight>", block, StringComparison.Ordinal);
    }

    [Fact]
    public void Teams_payload_is_an_adaptive_card_message()
    {
        var root = JsonDocument.Parse(NotificationSender.TeamsPayload(Msg("resolved"))).RootElement;
        Assert.Equal("message", root.GetProperty("type").GetString());
        var card = root.GetProperty("attachments")[0].GetProperty("content");
        Assert.Equal("1.4", card.GetProperty("version").GetString());
        Assert.Equal("Good", card.GetProperty("body")[0].GetProperty("color").GetString());
        Assert.Equal("Action.OpenUrl", card.GetProperty("actions")[0].GetProperty("type").GetString());
    }

    [Fact]
    public void Email_text_and_titles()
    {
        Assert.Equal("[RESOLVED] High <CPU> & co on web-1", NotificationSender.Title(Msg("resolved")));
        var text = NotificationSender.TextBody(Msg());
        Assert.Contains("Host: web-1", text, StringComparison.Ordinal);
        Assert.Contains("Started: 2026-12-06 12:00:00 UTC", text, StringComparison.Ordinal);
        Assert.Contains("Open in Hostlight: https://h.example/hosts/x", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Webhook_signature_is_hmac_sha256_hex() =>
        // echo -n '{"a":1}' | openssl dgst -sha256 -hmac secret
        Assert.Equal("sha256=aa9e2e3575f5d7098b6caccd790888c36d5fdb63342a73bada2d6a51747a8494", NotificationSender.Sign("secret", "{\"a\":1}"));

    [Theory]
    [InlineData(1, 30)]
    [InlineData(2, 60)]
    [InlineData(5, 480)]
    [InlineData(8, 3600)]
    [InlineData(20, 3600)]
    public void Delivery_backoff_doubles_up_to_an_hour(int attempts, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), NotificationDispatcher.Backoff(attempts));

    [Fact]
    public void Channel_settings_are_encrypted_when_a_key_is_set_and_readable_as_plain_json_before()
    {
        var box = new SecretBox(Options.Create(new AlertingOptions { SecretKey = "k1" }));
        var stored = box.Protect("{\"url\":\"https://x\"}");
        Assert.StartsWith("enc:v1:", stored, StringComparison.Ordinal);
        Assert.DoesNotContain("https://x", stored, StringComparison.Ordinal);
        Assert.Equal("{\"url\":\"https://x\"}", box.Unprotect(stored));
        Assert.NotEqual(stored, box.Protect("{\"url\":\"https://x\"}")); // random nonce
        Assert.Equal("{}", box.Unprotect("{}"));
        Assert.Throws<InvalidOperationException>(() => new SecretBox(Options.Create(new AlertingOptions { SecretKey = "k2" })).Unprotect(stored));
        var none = new SecretBox(Options.Create(new AlertingOptions()));
        Assert.False(none.Encrypts);
        Assert.Equal("{}", none.Protect("{}"));
        Assert.Throws<InvalidOperationException>(() => none.Unprotect(stored));
    }

    [Fact]
    public void Webhook_urls_are_redacted_to_scheme_and_host() =>
        Assert.Equal("https://hooks.slack.com/…", AlertingService.RedactUrl("https://hooks.slack.com/services/T0/B0/secret"));
}

using System.Globalization;
using Hostlight.Domain;
using Hostlight.Query;
using Hostlight.Storage.ClickHouse;

namespace Hostlight.UnitTests;

public class QueryWindowTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-05T10:00:10Z", CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("15m", 30, 31)]
    [InlineData("1h", 30, 121)]
    [InlineData("6h", 120, 181)]
    [InlineData("24h", 600, 145)]
    [InlineData("7d", 3600, 169)]
    public void Presets_pick_a_nice_step_and_bounded_points(string range, int stepSeconds, int points)
    {
        Assert.True(QueryWindow.TryResolve(range, null, null, null, Now, out var w, out var error), error);
        Assert.Equal(TimeSpan.FromSeconds(stepSeconds), w!.Step);
        Assert.Equal(points, w.Points);
        Assert.Equal(Now, w.To);
        Assert.Equal(0, w.GridStartMs % w.StepMs);
        Assert.True(w.GridStart <= w.From);
    }

    [Fact]
    public void Explicit_from_to_and_step_are_honored()
    {
        Assert.True(QueryWindow.TryResolve(null, "2026-12-05T09:00:00Z", "2026-12-05T09:10:00+00:00", "1m", Now, out var w, out _));
        Assert.Equal(TimeSpan.FromMinutes(1), w!.Step);
        Assert.Equal(10, w.Points); // [09:00, 09:10) in 1-minute buckets
        Assert.Equal(DateTimeOffset.Parse("2026-12-05T09:00:00Z", CultureInfo.InvariantCulture), w.GridStart);
    }

    [Theory]
    [InlineData(null, null, null, null, "Give 'range'")]
    [InlineData("1h", "2026-12-05T09:00:00Z", null, null, "either")]
    [InlineData("abc", null, null, null, "duration")]
    [InlineData("0m", null, null, null, "duration")]
    [InlineData("16d", null, null, null, "at most 15 days")]
    [InlineData(null, "2026-12-05T09:00:00", null, null, "time zone")]
    [InlineData(null, "yesterday", null, null, "ISO-8601")]
    [InlineData(null, "2026-12-05T09:00:00Z", "2026-12-05T08:00:00Z", null, "later than")]
    [InlineData(null, "2026-12-06T09:00:00Z", null, null, "later than")]
    [InlineData("1h", null, null, "1s", "at least 5s")]
    [InlineData("7d", null, null, "10s", "limit is 1500")]
    public void Invalid_ranges_are_rejected_with_a_reason(string? range, string? from, string? to, string? step, string expected)
    {
        Assert.False(QueryWindow.TryResolve(range, from, to, step, Now, out var w, out var error));
        Assert.Null(w);
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_to_far_in_the_future_is_clamped_to_now()
    {
        Assert.True(QueryWindow.TryResolve(null, "2026-12-05T09:00:00Z", "2027-01-01T00:00:00Z", null, Now, out var w, out _));
        Assert.Equal(Now, w!.To);
    }
}

public class SeriesMathTests
{
    // Grid: 10:00:00 to 10:02:00 in 30 s steps -> 4 points.
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-05T10:00:00Z", CultureInfo.InvariantCulture);
    private static readonly QueryWindow Window = new(T0, T0.AddMinutes(2), TimeSpan.FromSeconds(30));

    private static long Ms(int seconds) => T0.AddSeconds(seconds).ToUnixTimeMilliseconds();

    private static BucketStats Gauge(ulong id, int bucketSec, double avg, double min = 0, double max = 0) =>
        new(id, Ms(bucketSec), avg, min, max, avg, avg, Ms(bucketSec + 15), avg, Ms(bucketSec + 15));

    private static BucketStats Counter(ulong id, int bucketSec, double last, int lastAtSec) =>
        new(id, Ms(bucketSec), 0, 0, 0, 0, last, Ms(lastAtSec), last, Ms(lastAtSec));

    private static SeriesMeta Meta(ulong id, string metric, string type, params (string K, string V)[] labels) =>
        new(id, metric, type, "By", labels.ToDictionary(l => l.K, l => l.V));

    [Fact]
    public void Gauges_are_aligned_to_the_grid_with_gaps_as_null()
    {
        var metas = new[] { Meta(1, "g", "gauge", ("cpu.mode", "user")) };
        var (series, truncated) = SeriesMath.Build(Window, metas, [Gauge(1, 0, 0.5), Gauge(1, 60, 0.7)], ["cpu.mode"], Aggregation.Avg, 50);

        Assert.False(truncated);
        var s = Assert.Single(series);
        Assert.Equal(new double?[] { 0.5, null, 0.7, null }, s.Values);
        Assert.Equal("gauge", s.Kind);
        Assert.Equal("user", s.Labels["cpu.mode"]);
    }

    [Fact]
    public void Aggregation_selects_min_max_or_last()
    {
        var metas = new[] { Meta(1, "g", "gauge") };
        var b = new BucketStats(1, Ms(0), Avg: 2, Min: 1, Max: 3, Sum: 6, Last: 2.5, LastTsMs: Ms(20), First: 1, FirstTsMs: Ms(5));
        Assert.Equal(1, SeriesMath.Build(Window, metas, [b], [], Aggregation.Min, 50).Series[0].Values[0]);
        Assert.Equal(3, SeriesMath.Build(Window, metas, [b], [], Aggregation.Max, 50).Series[0].Values[0]);
        Assert.Equal(2.5, SeriesMath.Build(Window, metas, [b], [], Aggregation.Last, 50).Series[0].Values[0]);
        Assert.Equal(2, SeriesMath.Build(Window, metas, [b], [], Aggregation.Avg, 50).Series[0].Values[0]);
    }

    [Fact]
    public void Counter_rate_uses_the_previous_bucket_including_one_before_the_grid()
    {
        var metas = new[] { Meta(1, "system.network.io", "counter") };
        var buckets = new[]
        {
            Counter(1, -30, 1000, -5),   // base before the grid
            Counter(1, 0, 1600, 25),     // +600 B over 30 s = 20 B/s
            Counter(1, 30, 2200, 55),    // +600 B over 30 s = 20 B/s
            Counter(1, 90, 5000, 115),   // previous bucket (60) missing -> gap, not an average across it
        };

        var s = Assert.Single(SeriesMath.Build(Window, metas, buckets, [], Aggregation.Avg, 50).Series);

        Assert.Equal(new double?[] { 20, 20, null, null }, s.Values);
        Assert.Equal("By/s", s.Unit);
        Assert.Equal("rate", s.Kind);
    }

    [Fact]
    public void Without_an_adjacent_bucket_the_rate_comes_from_samples_inside_the_bucket()
    {
        var metas = new[] { Meta(1, "c", "counter") };
        var buckets = new[]
        {
            // First bucket of a new host: two samples 20 s apart, +400 B -> 20 B/s.
            new BucketStats(1, Ms(0), 0, 0, 0, 0, Last: 1400, LastTsMs: Ms(25), First: 1000, FirstTsMs: Ms(5)),
            // After a gap: one sample only -> no rate (never averaged across the gap).
            Counter(1, 60, 9000, 65),
        };
        var s = SeriesMath.Build(Window, metas, buckets, [], Aggregation.Avg, 50).Series[0];
        Assert.Equal(new double?[] { 20, null, null, null }, s.Values);

        // Reset inside a bucket without an adjacent base (last < first) -> no rate rather than a wrong one.
        var reset = new BucketStats(1, Ms(30), 0, 0, 0, 0, Last: 10, LastTsMs: Ms(55), First: 9500, FirstTsMs: Ms(35));
        Assert.Empty(SeriesMath.Build(Window, metas, [reset], [], Aggregation.Avg, 50).Series);
    }

    [Fact]
    public void Counter_reset_counts_as_growth_from_zero()
    {
        var metas = new[] { Meta(1, "c", "counter") };
        var s = SeriesMath.Build(Window, metas, [Counter(1, 0, 5000, 25), Counter(1, 30, 300, 55)], [], Aggregation.Avg, 50).Series[0];
        Assert.Equal(10, s.Values[1]); // 300 B since restart over 30 s
    }

    [Fact]
    public void Delta_counters_become_per_second_rates()
    {
        var metas = new[] { Meta(1, "d", "delta_counter") };
        var b = new BucketStats(1, Ms(30), 0, 0, 0, Sum: 90, 0, Ms(50), 0, Ms(35));
        Assert.Equal(3, SeriesMath.Build(Window, metas, [b], [], Aggregation.Avg, 50).Series[0].Values[1]);
    }

    [Fact]
    public void Grouping_sums_counters_and_bytes_but_averages_gauges()
    {
        var metas = new[]
        {
            Meta(1, "system.network.io", "counter", ("network.interface.name", "eth0"), ("network.io.direction", "receive")),
            Meta(2, "system.network.io", "counter", ("network.interface.name", "eth1"), ("network.io.direction", "receive")),
            Meta(3, "g", "gauge", ("cpu", "0")),
            Meta(4, "g", "gauge", ("cpu", "1")),
            Meta(5, "m", "updowncounter", ("state", "a")),
            Meta(6, "m", "updowncounter", ("state", "b")),
        };
        var buckets = new[]
        {
            Counter(1, 0, 0, 0), Counter(1, 30, 300, 30),   // 10 B/s
            Counter(2, 0, 0, 0), Counter(2, 30, 600, 30),   // 20 B/s
            Gauge(3, 0, 0.2), Gauge(4, 0, 0.6),
            Gauge(5, 0, 100), Gauge(6, 0, 50),
        };

        var (series, _) = SeriesMath.Build(Window, metas, buckets, ["network.io.direction"], Aggregation.Avg, 50);

        Assert.Equal(30, series.Single(s => s.Metric == "system.network.io").Values[1]);
        Assert.Equal(0.4, series.Single(s => s.Metric == "g").Values[0]!.Value, 9);
        Assert.Equal(150, series.Single(s => s.Metric == "m").Values[0]);
        Assert.Equal("", series.Single(s => s.Metric == "g").Labels["network.io.direction"]);
    }

    [Fact]
    public void Output_is_capped_and_flagged_as_truncated()
    {
        var metas = Enumerable.Range(1, 5).Select(i => Meta((ulong)i, "g", "gauge", ("k", i.ToString(CultureInfo.InvariantCulture)))).ToArray();
        var buckets = metas.Select(m => Gauge(m.SeriesId, 0, 1)).ToArray();
        var (series, truncated) = SeriesMath.Build(Window, metas, buckets, ["k"], Aggregation.Avg, 3);
        Assert.True(truncated);
        Assert.Equal(3, series.Count);
    }

    [Fact]
    public void Series_without_points_in_the_grid_are_omitted()
    {
        var metas = new[] { Meta(1, "c", "counter") };
        Assert.Empty(SeriesMath.Build(Window, metas, [Counter(1, -30, 5, -5)], [], Aggregation.Avg, 50).Series);
    }

    private static BucketStats Sample(ulong id, int bucketSec, double v, int firstSec, int lastSec) =>
        new(id, Ms(bucketSec), v, v, v, v, v, Ms(lastSec), v, Ms(firstSec));

    [Fact]
    public void A_replaced_series_is_not_counted_twice_in_the_bucket_where_it_changed()
    {
        // The agent restarted at 0:37 with new labels: series 1 stops, series 2 continues the same memory figure.
        var metas = new[] { Meta(1, "system.memory.usage", "updown"), Meta(2, "system.memory.usage", "updown") };
        var buckets = new[]
        {
            Sample(1, 0, 10, 0, 25), Sample(1, 30, 10, 30, 35),
            Sample(2, 30, 12, 40, 55), Sample(2, 60, 12, 60, 85), Sample(2, 90, 12, 90, 115),
        };
        var s = Assert.Single(SeriesMath.Build(Window, metas, buckets, [], Aggregation.Avg, 50).Series);
        Assert.Equal(new double?[] { 10, 12, 12, 12 }, s.Values);
    }

    [Fact]
    public void Series_that_continue_are_summed_even_when_their_samples_do_not_overlap_in_a_bucket()
    {
        // Two hosts scraped once per bucket at different moments.
        var metas = new[] { Meta(1, "system.memory.usage", "updown"), Meta(2, "system.memory.usage", "updown") };
        var buckets = Enumerable.Range(0, 4).SelectMany(i => new[]
        {
            Sample(1, i * 30, 10, i * 30 + 5, i * 30 + 5),
            Sample(2, i * 30, 12, i * 30 + 20, i * 30 + 20),
        });
        var s = Assert.Single(SeriesMath.Build(Window, metas, buckets, [], Aggregation.Avg, 50).Series);
        Assert.Equal(new double?[] { 22, 22, 22, 22 }, s.Values);
    }
}

public class HostSummaryTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-05T10:00:00Z", CultureInfo.InvariantCulture);

    private static HostRecord Host(DateTimeOffset? heartbeat = null, DateTimeOffset? revoked = null) => new()
    {
        AgentId = Guid.NewGuid(), HostName = "h", MachineId = "m", LastHeartbeatAt = heartbeat, RevokedAt = revoked,
    };

    [Fact]
    public void Status_follows_metric_freshness_then_heartbeat()
    {
        Assert.Equal("online", HostStatus.Compute(Now, Host(), Now.AddSeconds(-30), true));
        Assert.Equal("stale", HostStatus.Compute(Now, Host(), Now.AddMinutes(-4), true));
        // Regression (independent test U3): a stopped host stayed "Stale" for 15 minutes while
        // the "Host not reporting" alert (5 minutes) was already firing.
        Assert.Equal("offline", HostStatus.Compute(Now, Host(), Now.AddMinutes(-6), true));
        Assert.Equal("stale", HostStatus.Compute(Now, Host(Now.AddSeconds(-30)), null, true));
        Assert.Equal("offline", HostStatus.Compute(Now, Host(Now.AddHours(-1)), null, true));
        Assert.Equal("pending", HostStatus.Compute(Now, Host(), null, true));
        Assert.Equal("revoked", HostStatus.Compute(Now, Host(Now, Now), Now, true));
        // ClickHouse down: the heartbeat decides.
        Assert.Equal("online", HostStatus.Compute(Now, Host(Now.AddSeconds(-30)), null, false));
        Assert.Equal("offline", HostStatus.Compute(Now, Host(Now.AddHours(-1)), null, false));
    }

    private static LatestValue V(string metric, double value, params (string K, string V)[] labels) =>
        new("a", metric, labels.ToDictionary(l => l.K, l => l.V), value, Now);

    [Fact]
    public void Summary_derives_cpu_memory_swap_and_filesystems()
    {
        var s = HostSummaryBuilder.Build(
        [
            V("system.cpu.utilization", 0.75, ("cpu.mode", "idle")),
            V("system.cpu.utilization", 0.2, ("cpu.mode", "user")),
            V("system.memory.usage", 4e9, ("system.memory.state", "used")),
            V("system.memory.limit", 16e9),
            V("system.paging.usage", 1e9, ("system.paging.state", "used")),
            V("system.paging.usage", 3e9, ("system.paging.state", "free")),
            V("system.cpu.load_average.1m", 1.5),
            V("system.uptime", 3600),
            V("system.filesystem.usage", 30, ("system.filesystem.mountpoint", "/"), ("system.filesystem.state", "used"), ("system.device", "/dev/sda1"), ("system.filesystem.type", "ext4")),
            V("system.filesystem.usage", 70, ("system.filesystem.mountpoint", "/"), ("system.filesystem.state", "free")),
            V("system.filesystem.usage", 5, ("system.filesystem.mountpoint", "/"), ("system.filesystem.state", "reserved")),
            V("system.filesystem.usage", 90, ("system.filesystem.mountpoint", "/data"), ("system.filesystem.state", "used")),
            V("system.filesystem.usage", 10, ("system.filesystem.mountpoint", "/data"), ("system.filesystem.state", "free")),
        ]);

        Assert.Equal(0.25, s.CpuUtilization!.Value, 9);
        Assert.Equal(0.25, s.MemoryUtilization);
        Assert.Equal(4e9, s.SwapTotalBytes);
        Assert.Equal(0.25, s.SwapUtilization);
        Assert.Equal(1.5, s.Load1m);
        Assert.Null(s.Load5m);
        Assert.Equal(3600, s.UptimeSeconds);
        Assert.Equal(["/", "/data"], s.Filesystems.Select(f => f.Mountpoint));
        Assert.Equal(0.3, s.Filesystems[0].Utilization);
        Assert.Equal("/dev/sda1", s.Filesystems[0].Device);
        Assert.Equal(0.9, s.MaxFilesystemUtilization);
        Assert.Equal(Now, s.LastSampleAt);
    }

    [Fact]
    public void Empty_input_means_no_data_not_zero()
    {
        var s = HostSummaryBuilder.Build([]);
        Assert.Null(s.CpuUtilization);
        Assert.Null(s.MemoryUtilization);
        Assert.Null(s.LastSampleAt);
        Assert.Empty(s.Filesystems);
    }

    [Fact]
    public void Host_with_no_swap_reports_null_swap_utilization()
    {
        var s = HostSummaryBuilder.Build([V("system.paging.usage", 0, ("system.paging.state", "used")), V("system.paging.usage", 0, ("system.paging.state", "free"))]);
        Assert.Equal(0, s.SwapTotalBytes);
        Assert.Null(s.SwapUtilization);
    }
}

public class QueryHelpersTests
{
    [Theory]
    [InlineData("web-01")]
    [InlineData("ünïcode host")]
    [InlineData("")]
    public void Host_cursor_round_trips(string name)
    {
        var c = new HostCursor(name, Guid.NewGuid());
        var encoded = c.Encode();
        Assert.Equal(c, HostCursor.Decode(encoded));
        Assert.DoesNotContain('+', encoded);
        Assert.DoesNotContain('/', encoded);
    }

    [Theory]
    [InlineData("not-a-cursor!!")]
    [InlineData("AAAA")]
    [InlineData("")]
    public void Malformed_cursor_is_null(string cursor) => Assert.Null(HostCursor.Decode(cursor));

    [Fact]
    public void Array_parameter_accepts_only_plain_identifiers()
    {
        Assert.Equal("['system.cpu.utilization','a-b:c/d']", ClickHouseClient.ArrayParam(["system.cpu.utilization", "a-b:c/d"]));
        Assert.Throws<ArgumentException>(() => ClickHouseClient.ArrayParam(["x'] OR 1=1 --"]));
        Assert.Throws<ArgumentException>(() => ClickHouseClient.ArrayParam([""]));
    }
}

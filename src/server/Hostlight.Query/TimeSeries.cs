namespace Hostlight.Query;

/// <summary>How values inside one bucket of one series are combined (gauges only).</summary>
public enum Aggregation { Avg, Min, Max, Last }

/// <summary>A stored series: identity, type and labels (from metric_series).</summary>
public sealed record SeriesMeta(ulong SeriesId, string Metric, string Type, string Unit, IReadOnlyDictionary<string, string> Labels);

/// <summary>Per-series, per-bucket statistics read from metric_samples.</summary>
public sealed record BucketStats(ulong SeriesId, long BucketMs, double Avg, double Min, double Max, double Sum, double Last, long LastTsMs,
    double First, long FirstTsMs);

/// <summary>One chart line: the metric, the grouping labels, and one value per grid point (null = no data).</summary>
public sealed record SeriesResult(string Metric, string Unit, string Kind, IReadOnlyDictionary<string, string> Labels, double?[] Values);

/// <summary>
/// Turns bucketed samples into aligned chart series. Pure functions, no I/O.
/// <list type="bullet">
/// <item>Gauges and up-down counters: the bucket value is the chosen aggregation
/// (avg by default); series in one group are averaged for gauges and summed for
/// up-down counters (e.g. bytes).</item>
/// <item>Cumulative counters: per-second rate between the last sample of a bucket
/// and the last sample of the previous bucket. A drop is a counter reset and
/// counts as growth from zero. Without an adjacent previous bucket (first data,
/// or after a gap) the rate comes from the first and last samples inside the
/// bucket, so a new host shows rates as soon as a bucket holds two samples and
/// nothing is averaged across a gap. Rates of series in one group are summed.</item>
/// <item>Delta counters: sum of the bucket divided by the step (per-second rate).</item>
/// </list>
/// When series are summed, a series whose data ends in a bucket and another of the same group whose data starts
/// in that bucket after the first one's last sample are one series that was replaced (an agent restarted with
/// different labels, so its series identity changed): only the newer one counts, so the line does not double
/// for that bucket. Series that continue into neighbouring buckets are always summed.
/// </summary>
public static class SeriesMath
{
    public const string RateSuffix = "/s";

    public static bool IsCumulativeCounter(string type) => type == "counter";

    public static bool IsDeltaCounter(string type) => type == "delta_counter";

    public static bool IsRate(string type) => IsCumulativeCounter(type) || IsDeltaCounter(type);

    /// <summary>
    /// Builds output series. <paramref name="buckets"/> may include a bucket just
    /// before the grid (index -1), used only as the base for counter rates.
    /// </summary>
    public static (IReadOnlyList<SeriesResult> Series, bool Truncated) Build(
        QueryWindow window, IReadOnlyList<SeriesMeta> metas, IEnumerable<BucketStats> buckets,
        IReadOnlyList<string> groupBy, Aggregation agg, int maxGroups)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(metas);
        ArgumentNullException.ThrowIfNull(buckets);
        ArgumentNullException.ThrowIfNull(groupBy);
        var n = window.Points;
        var start = window.GridStartMs;
        var step = window.StepMs;
        var byId = metas.ToDictionary(m => m.SeriesId);

        // Per-series values on the grid.
        var perSeries = new Dictionary<ulong, double?[]>();
        var spans = new Dictionary<ulong, (long First, long Last)[]>();
        foreach (var g in buckets.Where(b => byId.ContainsKey(b.SeriesId)).GroupBy(b => b.SeriesId))
        {
            var meta = byId[g.Key];
            var values = new double?[n];
            var span = new (long First, long Last)[n];
            BucketStats? prev = null;
            long prevIdx = long.MinValue;
            foreach (var b in g.OrderBy(b => b.BucketMs))
            {
                var idx = Floor(b.BucketMs - start, step);
                if (idx >= n)
                {
                    continue;
                }
                double? v;
                if (IsCumulativeCounter(meta.Type))
                {
                    v = null;
                    if (prev is not null && idx == prevIdx + 1 && b.LastTsMs > prev.LastTsMs)
                    {
                        var dt = (b.LastTsMs - prev.LastTsMs) / 1000.0;
                        var delta = b.Last >= prev.Last ? b.Last - prev.Last : b.Last; // reset: growth from zero
                        v = delta / dt;
                    }
                    else if (b.LastTsMs > b.FirstTsMs && b.Last >= b.First)
                    {
                        v = (b.Last - b.First) / ((b.LastTsMs - b.FirstTsMs) / 1000.0);
                    }
                    prev = b;
                    prevIdx = idx;
                }
                else if (IsDeltaCounter(meta.Type))
                {
                    v = b.Sum / (step / 1000.0);
                }
                else
                {
                    v = agg switch
                    {
                        Aggregation.Min => b.Min,
                        Aggregation.Max => b.Max,
                        Aggregation.Last => b.Last,
                        _ => b.Avg,
                    };
                }
                if (idx >= 0 && v is { } x && double.IsFinite(x))
                {
                    values[idx] = x;
                    span[idx] = (b.FirstTsMs, b.LastTsMs);
                }
            }
            perSeries[g.Key] = values;
            spans[g.Key] = span;
        }

        // Group series by metric + requested labels.
        var groups = new SortedDictionary<string, (SeriesMeta First, Dictionary<string, string> Labels, List<ulong> Members)>(StringComparer.Ordinal);
        foreach (var (id, values) in perSeries)
        {
            var meta = byId[id];
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in groupBy)
            {
                labels[key] = meta.Labels.TryGetValue(key, out var v) ? v : "";
            }
            var groupKey = meta.Metric + "\u0001" + string.Join("\u0001", groupBy.Select(k => labels[k]));
            if (!groups.TryGetValue(groupKey, out var entry))
            {
                entry = (meta, labels, []);
                groups[groupKey] = entry;
            }
            entry.Members.Add(id);
        }

        var result = new List<SeriesResult>();
        foreach (var (_, (first, labels, members)) in groups)
        {
            if (result.Count >= maxGroups)
            {
                return (result, true);
            }
            var combined = new double?[n];
            var average = !IsRate(first.Type) && first.Type == "gauge";
            var cells = new List<Cell>();
            var bounds = members.ToDictionary(id => id, id =>
                (First: Array.FindIndex(perSeries[id], v => v.HasValue), Last: Array.FindLastIndex(perSeries[id], v => v.HasValue)));
            for (var i = 0; i < n; i++)
            {
                double sum = 0, min = double.MaxValue, max = double.MinValue;
                var count = 0;
                cells.Clear();
                foreach (var id in members)
                {
                    if (perSeries[id][i] is { } x)
                    {
                        min = Math.Min(min, x);
                        max = Math.Max(max, x);
                        cells.Add(new Cell(x, spans[id][i].First, spans[id][i].Last, bounds[id].First == i, bounds[id].Last == i));
                        count++;
                    }
                }
                sum = average ? cells.Sum(c => c.V) : SumOfSuccessions(cells);
                if (count == 0)
                {
                    continue;
                }
                combined[i] = agg switch
                {
                    Aggregation.Max when !IsRate(first.Type) => max,
                    Aggregation.Min when !IsRate(first.Type) => min,
                    _ => average ? sum / count : sum,
                };
            }
            if (Array.TrueForAll(combined, v => v is null))
            {
                continue; // only the base bucket before the grid had data
            }
            var kind = IsRate(first.Type) ? "rate" : first.Type == "gauge" ? "gauge" : "sum";
            var unit = IsRate(first.Type) ? first.Unit + RateSuffix : first.Unit;
            result.Add(new SeriesResult(first.Metric, unit, kind, labels, combined));
        }
        return (result, false);
    }

    /// <summary>
    /// Sums values of one bucket, treating a cell that starts after another ended as its replacement
    /// (the later value wins) rather than as a separate series.
    /// </summary>
    internal static double SumOfSuccessions(List<Cell> cells)
    {
        if (cells.Count < 2)
        {
            return cells.Count == 0 ? 0 : cells[0].V;
        }
        var chains = new List<Cell>();
        foreach (var c in cells.OrderBy(c => c.First).ThenBy(c => c.Last))
        {
            var j = c.StartsHere ? chains.FindIndex(ch => ch.EndsHere && ch.Last < c.First) : -1;
            if (j >= 0)
            {
                chains[j] = c;
            }
            else
            {
                chains.Add(c);
            }
        }
        return chains.Sum(ch => ch.V);
    }

    /// <summary>One series' value in one bucket, with the time span of its samples there.</summary>
    internal readonly record struct Cell(double V, long First, long Last, bool StartsHere, bool EndsHere);

    private static long Floor(long a, long b) => a >= 0 ? a / b : -((-a + b - 1) / b);
}

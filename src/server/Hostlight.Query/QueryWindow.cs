using System.Globalization;
using System.Text.RegularExpressions;

namespace Hostlight.Query;

/// <summary>
/// A validated query time range aligned to a step. Buckets start at
/// <see cref="GridStart"/> and are <see cref="Step"/> wide; there are
/// <see cref="Points"/> of them, the last one containing <see cref="To"/>.
/// </summary>
public sealed record QueryWindow(DateTimeOffset From, DateTimeOffset To, TimeSpan Step)
{
    /// <summary>Raw samples are kept 15 days (metric_samples TTL); longer ranges cannot return data.</summary>
    public static readonly TimeSpan MaxRange = TimeSpan.FromDays(15);

    /// <summary>Target number of points per series when the step is chosen automatically.</summary>
    public const int TargetPoints = 240;

    /// <summary>Upper bound on points per series, also for an explicit step.</summary>
    public const int MaxPoints = 1500;

    /// <summary>Smallest automatic step. Agents report every 15 s by default; a 30 s bucket
    /// always holds at least one sample, so charts do not break into gaps from jitter.</summary>
    public static readonly TimeSpan MinAutoStep = TimeSpan.FromSeconds(30);

    /// <summary>Smallest explicit step.</summary>
    public static readonly TimeSpan MinStep = TimeSpan.FromSeconds(5);

    private static readonly int[] NiceSteps = [30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 21600, 43200, 86400];

    public long StepMs => (long)Step.TotalMilliseconds;

    public long GridStartMs => From.ToUnixTimeMilliseconds() / StepMs * StepMs;

    public DateTimeOffset GridStart => DateTimeOffset.FromUnixTimeMilliseconds(GridStartMs);

    public int Points => (int)(((To.ToUnixTimeMilliseconds() - 1) / StepMs * StepMs - GridStartMs) / StepMs) + 1;

    /// <summary>Picks the smallest "nice" step that keeps a range near <see cref="TargetPoints"/>.</summary>
    public static TimeSpan AutoStep(TimeSpan range)
    {
        var wanted = range.TotalSeconds / TargetPoints;
        foreach (var s in NiceSteps)
        {
            if (s >= wanted)
            {
                return TimeSpan.FromSeconds(Math.Max(s, MinAutoStep.TotalSeconds));
            }
        }
        return TimeSpan.FromSeconds(NiceSteps[^1]);
    }

    /// <summary>
    /// Resolves query parameters: either <paramref name="range"/> (a duration such as
    /// 15m, 1h, 24h, 7d, ending now) or <paramref name="from"/> and optional
    /// <paramref name="to"/> as ISO-8601 timestamps with an offset. <paramref name="step"/>
    /// is an optional duration; when absent the step is chosen automatically.
    /// </summary>
    public static bool TryResolve(string? range, string? from, string? to, string? step, DateTimeOffset now,
        out QueryWindow? window, out string? error)
    {
        window = null;
        error = null;
        DateTimeOffset start, end;
        if (!string.IsNullOrEmpty(range))
        {
            if (!string.IsNullOrEmpty(from) || !string.IsNullOrEmpty(to))
            {
                error = "Use either 'range' or 'from'/'to', not both.";
                return false;
            }
            if (!TryParseDuration(range, out var d) || d <= TimeSpan.Zero)
            {
                error = "'range' must be a duration such as 15m, 1h, 6h, 24h or 7d.";
                return false;
            }
            end = now;
            start = now - d;
        }
        else
        {
            if (string.IsNullOrEmpty(from))
            {
                error = "Give 'range' (e.g. 1h) or 'from' (ISO-8601 timestamp).";
                return false;
            }
            if (!TryParseTimestamp(from, out start))
            {
                error = "'from' must be an ISO-8601 timestamp with a time zone, e.g. 2026-12-05T10:00:00Z.";
                return false;
            }
            end = now;
            if (!string.IsNullOrEmpty(to) && !TryParseTimestamp(to, out end))
            {
                error = "'to' must be an ISO-8601 timestamp with a time zone, e.g. 2026-12-05T11:00:00Z.";
                return false;
            }
            if (end <= start)
            {
                error = "'to' must be later than 'from'.";
                return false;
            }
            if (end > now + TimeSpan.FromMinutes(5))
            {
                end = now;
                if (end <= start)
                {
                    error = "'from' is in the future.";
                    return false;
                }
            }
        }
        var span = end - start;
        if (span > MaxRange)
        {
            error = $"The time range may be at most {MaxRange.TotalDays:0} days (raw metric retention).";
            return false;
        }
        TimeSpan stepValue;
        if (string.IsNullOrEmpty(step))
        {
            stepValue = AutoStep(span);
        }
        else if (!TryParseDuration(step, out stepValue) || stepValue < MinStep)
        {
            error = $"'step' must be a duration of at least {MinStep.TotalSeconds:0}s, e.g. 30s or 5m.";
            return false;
        }
        var w = new QueryWindow(start, end, stepValue);
        if (w.Points > MaxPoints)
        {
            error = $"This range and step give {w.Points} points per series; the limit is {MaxPoints}. Use a larger step.";
            return false;
        }
        window = w;
        return true;
    }

    private static readonly Regex DurationRegex = new(@"^(\d{1,6})(s|m|h|d)$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Parses 30s, 15m, 6h, 7d.</summary>
    public static bool TryParseDuration(string? s, out TimeSpan d)
    {
        d = default;
        var m = DurationRegex.Match(s ?? "");
        if (!m.Success)
        {
            return false;
        }
        var n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        d = m.Groups[2].Value switch
        {
            "s" => TimeSpan.FromSeconds(n),
            "m" => TimeSpan.FromMinutes(n),
            "h" => TimeSpan.FromHours(n),
            _ => TimeSpan.FromDays(n),
        };
        return true;
    }

    private static bool TryParseTimestamp(string s, out DateTimeOffset t)
    {
        // An explicit offset or Z is required so the range is never interpreted in the server's zone.
        var hasZone = s.EndsWith('Z') || s.EndsWith('z') || Regex.IsMatch(s, @"[+-]\d{2}:?\d{2}$");
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out t) & hasZone;
    }
}

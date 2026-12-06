using System.Text;
using System.Text.RegularExpressions;
using Hostlight.Domain;

namespace Hostlight.Query;

/// <summary>An attribute condition: <c>@key:value</c> (or <c>-@key:value</c> to exclude).</summary>
public sealed record AttributeCondition(string Key, string Value, bool Exclude);

/// <summary>
/// What a log search or live tail matches. The same filter becomes ClickHouse SQL
/// (<see cref="LogSql"/>) for search and runs in memory (<see cref="Matches"/>) for
/// live tail, and both must agree (unit-tested together).
/// </summary>
public sealed record LogFilter
{
    public const int MaxValuesPerField = 20;
    public const int MaxTerms = 10;
    public const int MaxTermLength = 256;

    public IReadOnlyList<string> HostIds { get; init; } = [];
    public IReadOnlyList<string> HostNames { get; init; } = [];
    public IReadOnlyList<string> Services { get; init; } = [];
    public IReadOnlyList<string> Sources { get; init; } = [];
    /// <summary>Lowest severity number to include; null includes everything, also unknown severity.</summary>
    public byte? MinSeverity { get; init; }
    /// <summary>Case-insensitive substrings that must all appear in the body.</summary>
    public IReadOnlyList<string> Terms { get; init; } = [];
    /// <summary>Case-insensitive substrings that must not appear in the body.</summary>
    public IReadOnlyList<string> ExcludedTerms { get; init; } = [];
    public IReadOnlyList<AttributeCondition> Attributes { get; init; } = [];

    public bool Matches(LogRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (HostIds.Count > 0 && !HostIds.Contains(row.HostId, StringComparer.Ordinal))
        {
            return false;
        }
        if (HostNames.Count > 0 && !HostNames.Contains(row.HostName, StringComparer.Ordinal))
        {
            return false;
        }
        if (Services.Count > 0 && !Services.Contains(row.ServiceName, StringComparer.Ordinal))
        {
            return false;
        }
        if (Sources.Count > 0 && !Sources.Contains(row.Source, StringComparer.Ordinal))
        {
            return false;
        }
        if (MinSeverity is { } min && row.SeverityNumber < min)
        {
            return false;
        }
        foreach (var t in Terms)
        {
            if (!row.Body.Contains(t, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        foreach (var t in ExcludedTerms)
        {
            if (row.Body.Contains(t, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        foreach (var a in Attributes)
        {
            var value = "";
            foreach (var kv in row.Attributes)
            {
                if (string.Equals(kv.Key, a.Key, StringComparison.Ordinal))
                {
                    value = kv.Value;
                    break;
                }
            }
            if (string.Equals(value, a.Value, StringComparison.Ordinal) == a.Exclude)
            {
                return false;
            }
        }
        return true;
    }
}

/// <summary>
/// Parses the search box: words and "quoted phrases" must appear in the message
/// (case-insensitive), a leading <c>-</c> excludes, and <c>host:</c>, <c>service:</c>,
/// <c>source:</c>, <c>level:</c> (minimum severity) and <c>@attribute:</c> filter fields.
/// Anything else, including other <c>word:value</c> text such as URLs, is searched as text.
/// </summary>
public static partial class LogQueryParser
{
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_.\-/]{0,127}$")]
    private static partial Regex AttributeKeyRegex();

    public static bool TryParse(string? text, LogFilter baseFilter, out LogFilter filter, out string? error)
    {
        ArgumentNullException.ThrowIfNull(baseFilter);
        filter = baseFilter;
        error = null;
        var terms = new List<string>(baseFilter.Terms);
        var excluded = new List<string>(baseFilter.ExcludedTerms);
        var hosts = new List<string>(baseFilter.HostNames);
        var services = new List<string>(baseFilter.Services);
        var sources = new List<string>(baseFilter.Sources);
        var attrs = new List<AttributeCondition>(baseFilter.Attributes);
        var min = baseFilter.MinSeverity;

        foreach (var (raw, quoted, negatedPhrase) in Tokenize(text ?? ""))
        {
            var token = raw;
            var negate = negatedPhrase;
            if (!quoted && token.Length > 1 && token[0] == '-')
            {
                negate = true;
                token = token[1..];
            }
            var colon = quoted ? -1 : token.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0 && colon < token.Length - 1)
            {
                var key = token[..colon];
                var value = Unquote(token[(colon + 1)..]);
                if (key.StartsWith('@') && AttributeKeyRegex().IsMatch(key[1..]))
                {
                    attrs.Add(new AttributeCondition(key[1..], value, negate));
                    continue;
                }
                if (!negate)
                {
                    switch (key.ToLowerInvariant())
                    {
                        case "host":
                            hosts.Add(value);
                            continue;
                        case "service":
                            services.Add(value);
                            continue;
                        case "source":
                            sources.Add(value);
                            continue;
                        case "level" or "severity":
                            if (LogSeverity.MinNumberOf(value) is not { } level)
                            {
                                error = $"'{value}' is not a level. Use trace, debug, info, warn, error or fatal.";
                                return false;
                            }
                            min = level;
                            continue;
                        default:
                            break;
                    }
                }
            }
            var term = quoted ? raw : token;
            if (term.Length == 0)
            {
                continue;
            }
            if (term.Length > LogFilter.MaxTermLength)
            {
                error = $"Search terms can be at most {LogFilter.MaxTermLength} characters.";
                return false;
            }
            (negate ? excluded : terms).Add(term);
        }
        if (terms.Count + excluded.Count > LogFilter.MaxTerms)
        {
            error = $"Use at most {LogFilter.MaxTerms} search terms.";
            return false;
        }
        if (attrs.Count > LogFilter.MaxTerms)
        {
            error = $"Use at most {LogFilter.MaxTerms} attribute filters.";
            return false;
        }
        if (new[] { hosts.Count, services.Count, sources.Count, baseFilter.HostIds.Count }.Any(n => n > LogFilter.MaxValuesPerField))
        {
            error = $"Use at most {LogFilter.MaxValuesPerField} values per filter.";
            return false;
        }
        filter = baseFilter with
        {
            Terms = terms,
            ExcludedTerms = excluded,
            HostNames = hosts,
            Services = services,
            Sources = sources,
            Attributes = attrs,
            MinSeverity = min,
        };
        return true;
    }

    /// <summary>Splits on whitespace; double quotes group a phrase (also after a prefix such as -"..." or key:"...").</summary>
    internal static IEnumerable<(string Token, bool Quoted, bool Negated)> Tokenize(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }
            if (i >= text.Length)
            {
                yield break;
            }
            if (text[i] == '"')
            {
                var end = text.IndexOf('"', i + 1);
                if (end < 0)
                {
                    end = text.Length;
                }
                yield return (text[(i + 1)..end], true, false);
                i = end + 1;
                continue;
            }
            var sb = new StringBuilder();
            var inQuote = false;
            while (i < text.Length && (inQuote || !char.IsWhiteSpace(text[i])))
            {
                if (text[i] == '"')
                {
                    inQuote = !inQuote;
                }
                sb.Append(text[i]);
                i++;
            }
            var token = sb.ToString();
            // -"phrase" keeps the quotes out of the excluded text.
            if (token.Length > 2 && token[0] == '-' && token[1] == '"')
            {
                yield return (Unquote(token[1..]), true, true);
            }
            else
            {
                yield return (token, false, false);
            }
        }
    }

    private static string Unquote(string s) =>
        s.Length >= 2 && s[0] == '"' && s[^1] == '"' ? s[1..^1] : s.Length >= 1 && s[0] == '"' ? s[1..] : s;
}

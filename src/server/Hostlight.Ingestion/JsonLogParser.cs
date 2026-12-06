using System.Globalization;
using System.Text.Json;
using Hostlight.Domain;

namespace Hostlight.Ingestion;

/// <summary>The fields of a JSON log line (structured logging from Serilog, pino, zap, logrus, Python json loggers ...).</summary>
public sealed record ParsedJsonLog(string? Message, byte Severity, string? SeverityText, IReadOnlyList<KeyValuePair<string, string>> Fields, bool Cut);

/// <summary>
/// Turns a log body that is one JSON object into a message, a severity and attributes. Nested objects are
/// flattened with dots (<c>http.status</c>); arrays are kept as JSON text. The message comes from the first of
/// <see cref="MessageKeys"/> that holds a string, the level from <see cref="LevelKeys"/> (names, or pino/bunyan
/// numbers). Anything that is not a single JSON object is left alone.
/// </summary>
public static class JsonLogParser
{
    public static readonly string[] MessageKeys = ["message", "msg", "@m", "@mt", "log"];
    public static readonly string[] LevelKeys = ["level", "severity", "lvl", "@l", "log.level", "levelname", "loglevel"];

    private static readonly JsonDocumentOptions Options = new() { MaxDepth = 16 };

    public static ParsedJsonLog? TryParse(string body, int maxFields, int maxKeyLength, int maxValueLength)
    {
        ArgumentNullException.ThrowIfNull(body);
        var span = body.AsSpan().Trim();
        if (span.Length < 2 || span[0] != '{' || span[^1] != '}')
        {
            return null;
        }
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body, Options);
        }
        catch (JsonException)
        {
            return null;
        }
        using (doc)
        {
            var fields = new List<KeyValuePair<string, string>>();
            var cut = false;
            Flatten(doc.RootElement, "", fields, maxFields, maxKeyLength, maxValueLength, ref cut);

            string? message = null;
            foreach (var key in MessageKeys)
            {
                if (doc.RootElement.TryGetProperty(key, out var m) && m.ValueKind == JsonValueKind.String)
                {
                    message = m.GetString();
                    fields.RemoveAll(f => f.Key == key);
                    break;
                }
            }
            byte severity = 0;
            string? severityText = null;
            foreach (var key in LevelKeys)
            {
                var i = fields.FindIndex(f => f.Key == key);
                if (i < 0)
                {
                    continue;
                }
                var raw = fields[i].Value;
                severity = int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? FromNumber(n) : LogSeverity.FromText(raw);
                if (severity > 0)
                {
                    severityText = char.IsAsciiDigit(raw[0]) ? LogSeverity.LevelOf(severity).ToUpperInvariant() : raw.Trim().ToUpperInvariant();
                    fields.RemoveAt(i);
                    break;
                }
            }
            return new ParsedJsonLog(message, severity, severityText, fields, cut);
        }
    }

    /// <summary>pino and bunyan levels: 10 trace, 20 debug, 30 info, 40 warn, 50 error, 60 fatal.</summary>
    private static byte FromNumber(int n) => n switch
    {
        >= 60 => LogSeverity.Fatal,
        >= 50 => LogSeverity.Error,
        >= 40 => LogSeverity.Warn,
        >= 30 => LogSeverity.Info,
        >= 20 => LogSeverity.Debug,
        >= 10 => LogSeverity.Trace,
        _ => 0,
    };

    private static void Flatten(JsonElement e, string prefix, List<KeyValuePair<string, string>> into, int maxFields, int maxKey, int maxValue,
        ref bool cut)
    {
        foreach (var p in e.EnumerateObject())
        {
            if (p.Name.Length == 0)
            {
                continue;
            }
            var key = prefix.Length == 0 ? p.Name : prefix + "." + p.Name;
            if (p.Value.ValueKind == JsonValueKind.Object)
            {
                Flatten(p.Value, key, into, maxFields, maxKey, maxValue, ref cut);
                continue;
            }
            if (p.Value.ValueKind == JsonValueKind.Null)
            {
                continue;
            }
            if (into.Count >= maxFields)
            {
                cut = true;
                return;
            }
            var value = p.Value.ValueKind switch
            {
                JsonValueKind.String => p.Value.GetString()!,
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => p.Value.GetRawText(), // numbers as written; arrays as JSON
            };
            if (key.Length > maxKey)
            {
                key = key[..maxKey];
                cut = true;
            }
            if (value.Length > maxValue)
            {
                value = value[..maxValue];
                cut = true;
            }
            into.Add(new(key, value));
        }
    }
}

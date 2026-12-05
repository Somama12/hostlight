using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Hostlight.Storage.ClickHouse;

/// <summary>
/// Applies the embedded SQL migrations (Migrations/NNNN_name.sql) in order and
/// records them in schema_migrations. Refuses to run against a schema that is
/// newer than this binary.
/// </summary>
public sealed partial class ClickHouseMigrator(ClickHouseClient client, ILogger<ClickHouseMigrator> logger)
{
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,62}$")]
    private static partial Regex IdentifierRegex();

    [GeneratedRegex(@"\.Migrations\.(\d{4})_([a-z0-9_]+)\.sql$")]
    private static partial Regex ResourceRegex();

    public static IReadOnlyList<(int Version, string Name, string Sql)> LoadMigrations()
    {
        var asm = typeof(ClickHouseMigrator).Assembly;
        var list = new List<(int, string, string)>();
        foreach (var res in asm.GetManifestResourceNames())
        {
            var m = ResourceRegex().Match(res);
            if (!m.Success)
            {
                continue;
            }
            using var s = asm.GetManifestResourceStream(res)!;
            using var r = new StreamReader(s);
            list.Add((int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), m.Groups[2].Value, r.ReadToEnd()));
        }
        return [.. list.OrderBy(x => x.Item1)];
    }

    /// <summary>Splits a script into statements on semicolons that end a line; strips -- comments.</summary>
    public static IEnumerable<string> SplitStatements(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        var lines = sql.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => !l.TrimStart().StartsWith("--", StringComparison.Ordinal));
        var current = new List<string>();
        foreach (var line in lines)
        {
            current.Add(line);
            if (line.TrimEnd().EndsWith(';'))
            {
                var stmt = string.Join('\n', current).Trim().TrimEnd(';').Trim();
                if (stmt.Length > 0)
                {
                    yield return stmt;
                }
                current.Clear();
            }
        }
        var rest = string.Join('\n', current).Trim();
        if (rest.Length > 0)
        {
            yield return rest;
        }
    }

    public async Task MigrateAsync(CancellationToken ct)
    {
        if (!IdentifierRegex().IsMatch(client.Database))
        {
            throw new InvalidOperationException($"Invalid ClickHouse database name '{client.Database}'.");
        }
        await client.ExecuteAsync($"CREATE DATABASE IF NOT EXISTS {client.Database}", useDatabase: false, ct: ct).ConfigureAwait(false);
        await client.ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS schema_migrations
            (
                version    UInt32,
                name       String,
                applied_at DateTime64(3, 'UTC') DEFAULT now64(3)
            )
            ENGINE = MergeTree ORDER BY version
            """, ct: ct).ConfigureAwait(false);
        var currentText = await client.ExecuteAsync("SELECT max(version) FROM schema_migrations", ct: ct).ConfigureAwait(false);
        var current = int.Parse(currentText.Trim(), CultureInfo.InvariantCulture);
        var migrations = LoadMigrations();
        var latest = migrations.Count == 0 ? 0 : migrations[^1].Version;
        if (current > latest)
        {
            throw new InvalidOperationException(
                $"ClickHouse schema version {current} is newer than this server supports ({latest}). Upgrade the server.");
        }
        foreach (var (version, name, sql) in migrations.Where(m => m.Version > current))
        {
            logger.LogInformation("Applying ClickHouse migration {Version} {Name}", version, name);
            foreach (var stmt in SplitStatements(sql))
            {
                await client.ExecuteAsync(stmt, ct: ct).ConfigureAwait(false);
            }
            await client.ExecuteAsync("INSERT INTO schema_migrations (version, name) VALUES ({v:UInt32}, {n:String})",
                new Dictionary<string, string> { ["v"] = version.ToString(CultureInfo.InvariantCulture), ["n"] = name }, ct: ct).ConfigureAwait(false);
        }
    }
}

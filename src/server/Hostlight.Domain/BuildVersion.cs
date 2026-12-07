using System.Reflection;

namespace Hostlight.Domain;

/// <summary>
/// The server's version, from the assembly's informational version. Release
/// builds set it with <c>-p:Version=X.Y.Z -p:SourceRevisionId=COMMIT</c> (the
/// release workflow passes both to the image build); local builds report
/// <c>0.0.0-dev</c>, so a development build is never mistaken for a release.
/// </summary>
public static class BuildVersion
{
    private static readonly (string Version, string? Commit) Parsed = Parse(
        typeof(BuildVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>Semantic version without build metadata, e.g. <c>0.1.0</c> or <c>0.0.0-dev</c>.</summary>
    public static string Version => Parsed.Version;

    /// <summary>Source commit the build came from, when the build recorded one.</summary>
    public static string? Commit => Parsed.Commit;

    /// <summary>True for a release build: a version without a pre-release suffix.</summary>
    public static bool IsRelease => !Version.Contains('-', StringComparison.Ordinal);

    public static (string Version, string? Commit) Parse(string? informational)
    {
        if (string.IsNullOrWhiteSpace(informational))
        {
            return ("0.0.0-dev", null);
        }
        var plus = informational.IndexOf('+', StringComparison.Ordinal);
        if (plus < 0)
        {
            return (informational, null);
        }
        var commit = informational[(plus + 1)..];
        return (informational[..plus], commit.Length == 0 ? null : commit);
    }
}

/// <summary>Response of <c>GET /api/v1/version</c>.</summary>
public sealed record VersionResponse(string Version, string? Commit, bool Release);

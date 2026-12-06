using System.Security.Cryptography;

namespace Hostlight.Domain;

/// <summary>
/// Random bearer secrets (enrollment tokens, agent keys, session tokens). Only SHA-256 hashes are
/// stored. A prefix makes leaked secrets recognizable to secret scanners.
/// </summary>
public static class Secrets
{
    /// <summary>Prefix of enrollment tokens.</summary>
    public const string EnrollmentTokenPrefix = "hlet_";

    /// <summary>Prefix of agent keys.</summary>
    public const string AgentKeyPrefix = "hlak_";

    /// <summary>Prefix of ingest keys (OpenTelemetry SDKs and Collectors).</summary>
    public const string IngestKeyPrefix = "hlik_";

    /// <summary>Prefix of browser session tokens (cookie value).</summary>
    public const string SessionTokenPrefix = "hlst_";

    /// <summary>Number of characters of a secret that may be shown in the UI and logs.</summary>
    public const int DisplayLength = 12;

    /// <summary>Creates a new secret: prefix + 256 random bits in base64url.</summary>
    public static string Generate(string prefix)
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return prefix + Base64Url(bytes);
    }

    /// <summary>SHA-256 of the UTF-8 secret.</summary>
    public static byte[] Hash(string secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        return SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(secret));
    }

    /// <summary>The non-secret leading part of a secret, for display.</summary>
    public static string Display(string secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        return secret.Length <= DisplayLength ? secret : secret[..DisplayLength];
    }

    /// <summary>Rough shape check before any database lookup.</summary>
    public static bool LooksLike(string? secret, string prefix) =>
        secret is not null && secret.StartsWith(prefix, StringComparison.Ordinal) && secret.Length is > 20 and < 200;

    private static string Base64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

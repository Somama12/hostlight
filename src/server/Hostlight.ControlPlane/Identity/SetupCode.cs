using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace Hostlight.ControlPlane.Identity;

/// <summary>
/// One-time code that proves the person creating the first administrator can read
/// the server log (ADR-016). It guards the window between starting a fresh
/// install and finishing setup. Generated per process unless configured.
/// </summary>
public sealed class SetupCode
{
    // Crockford base32 without I, L, O, U: easy to read from a log and type.
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public SetupCode(IOptions<AuthOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Value = string.IsNullOrWhiteSpace(options.Value.SetupCode) ? Generate() : options.Value.SetupCode.Trim();
    }

    /// <summary>The code, formatted XXXX-XXXX-XXXX (60 random bits).</summary>
    public string Value { get; }

    public bool Matches(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }
        var a = System.Text.Encoding.UTF8.GetBytes(Normalize(candidate));
        var b = System.Text.Encoding.UTF8.GetBytes(Normalize(Value));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string Normalize(string s) => s.Replace("-", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal).Trim().ToUpperInvariant();

    private static string Generate()
    {
        Span<char> chars = stackalloc char[14];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = i is 4 or 9 ? '-' : Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }
        return new string(chars);
    }
}

using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace Hostlight.Alerting;

/// <summary>
/// Encrypts channel settings at rest with AES-256-GCM when Alerting:SecretKey is set.
/// Stored form: "enc:v1:" + base64(nonce | tag | ciphertext). Plain JSON is read as is, so
/// setting a key later works; settings are encrypted the next time they are saved.
/// </summary>
public sealed class SecretBox
{
    private const string Prefix = "enc:v1:";
    private readonly byte[]? _key;

    public SecretBox(IOptions<AlertingOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var secret = options.Value.SecretKey;
        _key = string.IsNullOrEmpty(secret) ? null : SHA256.HashData(Encoding.UTF8.GetBytes("hostlight-channel-config:" + secret));
    }

    public bool Encrypts => _key is not null;

    public string Protect(string plain)
    {
        ArgumentNullException.ThrowIfNull(plain);
        if (_key is null)
        {
            return plain;
        }
        var data = Encoding.UTF8.GetBytes(plain);
        var buf = new byte[12 + 16 + data.Length];
        var nonce = buf.AsSpan(0, 12);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(nonce, data, buf.AsSpan(28), buf.AsSpan(12, 16));
        return Prefix + Convert.ToBase64String(buf);
    }

    /// <exception cref="InvalidOperationException">Encrypted with a key that is not configured.</exception>
    public string Unprotect(string stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        if (!stored.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return stored;
        }
        if (_key is null)
        {
            throw new InvalidOperationException("Channel settings are encrypted but Alerting:SecretKey (HOSTLIGHT_SECRET_KEY) is not set.");
        }
        var buf = Convert.FromBase64String(stored[Prefix.Length..]);
        var plain = new byte[buf.Length - 28];
        using var aes = new AesGcm(_key, 16);
        try
        {
            aes.Decrypt(buf.AsSpan(0, 12), buf.AsSpan(28), buf.AsSpan(12, 16), plain);
        }
        catch (AuthenticationTagMismatchException ex)
        {
            throw new InvalidOperationException("Channel settings were encrypted with a different Alerting:SecretKey.", ex);
        }
        return Encoding.UTF8.GetString(plain);
    }
}

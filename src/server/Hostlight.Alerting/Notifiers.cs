using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Hostlight.Alerting;

/// <summary>What a notification says. Webhook receivers get it as JSON (snake_case, version 1).</summary>
public sealed record AlertMessage
{
    public int Version { get; init; } = 1;
    /// <summary>firing, resolved or test.</summary>
    public required string Status { get; init; }
    public Guid? RuleId { get; init; }
    public required string RuleName { get; init; }
    public required string Severity { get; init; }
    /// <summary>One line, e.g. "CPU usage 95.2 % (above 90 %) on web-1".</summary>
    public required string Summary { get; init; }
    public Guid? HostId { get; init; }
    public string? HostName { get; init; }
    public IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();
    public double? Value { get; init; }
    public double Threshold { get; init; }
    public string? Operator { get; init; }
    public string? Unit { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? ResolvedAt { get; init; }
    /// <summary>A reminder that a firing alert is still firing (the rule's repeat interval).</summary>
    public bool Repeat { get; init; }
    public string? Url { get; init; }
    public DateTimeOffset SentAt { get; init; }
}

/// <summary>Settings of a channel (decrypted). Only the fields of its type are used.</summary>
public sealed record ChannelConfig
{
    public IReadOnlyList<string>? Addresses { get; init; }
    public string? Url { get; init; }
    /// <summary>Webhook only: HMAC-SHA256 key for the X-Hostlight-Signature header.</summary>
    public string? Secret { get; init; }
}

/// <summary>A notification could not be delivered; the message is shown in the UI.</summary>
public sealed class NotificationException : Exception
{
    public NotificationException() { }
    public NotificationException(string message) : base(message) { }
    public NotificationException(string message, Exception inner) : base(message, inner) { }
}

public interface INotificationSender
{
    Task SendAsync(string channelType, ChannelConfig config, AlertMessage message, CancellationToken ct);
}

public static class AlertJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>Formats messages per channel type and sends them. HTTP calls time out after 10 s.</summary>
public sealed class NotificationSender(IHttpClientFactory httpFactory, IOptions<SmtpOptions> smtp) : INotificationSender
{
    public const string HttpClientName = "hostlight-notifications";
    public const string SignatureHeader = "X-Hostlight-Signature";

    public async Task SendAsync(string channelType, ChannelConfig config, AlertMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(message);
        switch (channelType)
        {
            case ChannelTypes.Email:
                await SendEmailAsync(config, message, ct).ConfigureAwait(false);
                break;
            case ChannelTypes.Slack:
                await PostJsonAsync(config.Url, SlackPayload(message), null, ct).ConfigureAwait(false);
                break;
            case ChannelTypes.Teams:
                await PostJsonAsync(config.Url, TeamsPayload(message), null, ct).ConfigureAwait(false);
                break;
            case ChannelTypes.Webhook:
                await PostJsonAsync(config.Url, JsonSerializer.Serialize(message, AlertJson.Options), config.Secret, ct).ConfigureAwait(false);
                break;
            default:
                throw new NotificationException($"Unknown channel type '{channelType}'.");
        }
    }

    public static string Title(AlertMessage m)
    {
        ArgumentNullException.ThrowIfNull(m);
        var tag = m.Status switch
        {
            "firing" => m.Repeat ? "STILL FIRING" : "FIRING",
            "resolved" => "RESOLVED",
            _ => "TEST",
        };
        var host = m.HostName is { Length: > 0 } h ? $" on {h}" : "";
        return $"[{tag}] {m.RuleName}{host}";
    }

    private static string Emoji(AlertMessage m) => m.Status switch
    {
        "resolved" => "✅",
        "test" => "🔔",
        _ => m.Severity == Severities.Critical ? "🔴" : m.Severity == Severities.Warning ? "🟠" : "🔵",
    };

    public static string TextBody(AlertMessage m)
    {
        ArgumentNullException.ThrowIfNull(m);
        var sb = new StringBuilder();
        sb.AppendLine(m.Summary).AppendLine();
        sb.Append("Rule: ").AppendLine(m.RuleName);
        sb.Append("Severity: ").AppendLine(m.Severity);
        if (m.HostName is not null)
        {
            sb.Append("Host: ").AppendLine(m.HostName);
        }
        if (m.Labels.TryGetValue(SignalReader.MountpointLabel, out var mp) || m.Labels.TryGetValue(Signals.MountpointLabel, out mp))
        {
            sb.Append("Mount point: ").AppendLine(mp);
        }
        if (m.StartedAt is { } s)
        {
            sb.Append("Started: ").AppendLine(s.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture));
        }
        if (m.ResolvedAt is { } r)
        {
            sb.Append("Resolved: ").AppendLine(r.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture));
        }
        if (m.Url is not null)
        {
            sb.AppendLine().Append("Open in Hostlight: ").AppendLine(m.Url);
        }
        return sb.ToString();
    }

    internal static string SlackPayload(AlertMessage m)
    {
        static string Esc(string s) => s.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
        var lines = new List<string> { $"{Emoji(m)} *{Esc(Title(m))}*", Esc(m.Summary) };
        var meta = $"Severity: {Esc(m.Severity)}";
        if (m.StartedAt is { } s)
        {
            meta += $" · started {s.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)}";
        }
        lines.Add(meta);
        if (m.Url is not null)
        {
            lines.Add($"<{m.Url}|Open in Hostlight>");
        }
        return JsonSerializer.Serialize(new
        {
            text = $"{Emoji(m)} {Title(m)}: {m.Summary}",
            blocks = new object[] { new { type = "section", text = new { type = "mrkdwn", text = string.Join('\n', lines) } } },
        });
    }

    /// <summary>Adaptive Card for a Teams "Workflows" incoming webhook (the Office 365 connectors are retired).</summary>
    internal static string TeamsPayload(AlertMessage m)
    {
        var facts = new List<object> { new { title = "Severity", value = m.Severity } };
        if (m.HostName is not null)
        {
            facts.Add(new { title = "Host", value = m.HostName });
        }
        if (m.StartedAt is { } s)
        {
            facts.Add(new { title = "Started", value = s.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture) });
        }
        var body = new List<object>
        {
            new { type = "TextBlock", text = $"{Emoji(m)} {Title(m)}", weight = "Bolder", size = "Medium", wrap = true,
                color = m.Status == "resolved" ? "Good" : m.Status == "firing" ? "Attention" : "Default" },
            new { type = "TextBlock", text = m.Summary, wrap = true },
            new { type = "FactSet", facts },
        };
        var card = new Dictionary<string, object>
        {
            ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
            ["type"] = "AdaptiveCard",
            ["version"] = "1.4",
            ["body"] = body,
        };
        if (m.Url is not null)
        {
            card["actions"] = new object[] { new { type = "Action.OpenUrl", title = "Open in Hostlight", url = m.Url } };
        }
        return JsonSerializer.Serialize(new
        {
            type = "message",
            attachments = new object[] { new { contentType = "application/vnd.microsoft.card.adaptive", content = card } },
        });
    }

    public static string Sign(string secret, string body) =>
        "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));

    private async Task PostJsonAsync(string? url, string json, string? secret, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new NotificationException("The channel has no valid URL.");
        }
        using var content = new StringContent(json, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        using var req = new HttpRequestMessage(HttpMethod.Post, uri) { Content = content };
        req.Headers.UserAgent.ParseAdd("Hostlight-Alerting/1");
        if (!string.IsNullOrEmpty(secret))
        {
            req.Headers.Add(SignatureHeader, Sign(secret, json));
        }
        using var client = httpFactory.CreateClient(HttpClientName);
        HttpResponseMessage resp;
        try
        {
            resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new NotificationException($"Could not reach {uri.Host}: {ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new NotificationException($"{uri.Host} did not answer within 10 s.", ex);
        }
        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (text.Length > 200)
                {
                    text = text[..200];
                }
                throw new NotificationException($"{uri.Host} answered {(int)resp.StatusCode} {resp.ReasonPhrase}{(text.Length > 0 ? ": " + text : "")}");
            }
        }
    }

    private async Task SendEmailAsync(ChannelConfig config, AlertMessage m, CancellationToken ct)
    {
        var o = smtp.Value;
        if (!o.IsConfigured)
        {
            throw new NotificationException("Email is not set up on the server: set SMTP_HOST and SMTP_FROM (Smtp:Host, Smtp:From).");
        }
        if (config.Addresses is not { Count: > 0 })
        {
            throw new NotificationException("The channel has no email addresses.");
        }
        using var msg = new MimeMessage();
        msg.From.Add(MailboxAddress.Parse(o.From!));
        foreach (var a in config.Addresses)
        {
            msg.To.Add(MailboxAddress.Parse(a));
        }
        msg.Subject = Title(m);
        msg.Body = new TextPart("plain") { Text = TextBody(m) };

        using var client = new SmtpClient { Timeout = 15_000 };
        var security = o.Security.ToLowerInvariant() switch
        {
            "none" => SecureSocketOptions.None,
            "starttls" => SecureSocketOptions.StartTls,
            "tls" => SecureSocketOptions.SslOnConnect,
            _ => SecureSocketOptions.Auto,
        };
        try
        {
            await client.ConnectAsync(o.Host!, o.Port, security, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(o.UserName))
            {
                await client.AuthenticateAsync(o.UserName, o.Password ?? "", ct).ConfigureAwait(false);
            }
            await client.SendAsync(msg, ct).ConfigureAwait(false);
            await client.DisconnectAsync(true, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MailKit.Net.Smtp.SmtpCommandException or MailKit.Net.Smtp.SmtpProtocolException or MailKit.ServiceNotConnectedException
            or MailKit.Security.AuthenticationException or System.Net.Sockets.SocketException or IOException or SslHandshakeException or TimeoutException)
        {
            throw new NotificationException($"Email via {o.Host}:{o.Port} failed: {ex.Message}", ex);
        }
    }
}

namespace Hostlight.Alerting;

/// <summary>Configuration section "Alerting".</summary>
public sealed class AlertingOptions
{
    public const string Section = "Alerting";

    /// <summary>Runs the evaluator and dispatcher. Off in most integration tests, which drive them directly.</summary>
    public bool Enabled { get; set; } = true;

    public int EvaluationIntervalSeconds { get; set; } = 30;

    public int DispatchIntervalSeconds { get; set; } = 5;

    /// <summary>Alert history and finished deliveries older than this are deleted.</summary>
    public int HistoryRetentionDays { get; set; } = 30;

    /// <summary>A notification is given up after this many failed attempts (about 4 hours of backoff).</summary>
    public int MaxDeliveryAttempts { get; set; } = 10;

    /// <summary>Base URL of the dashboard for links in notifications, e.g. https://hostlight.example.com.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>
    /// Key that encrypts notification channel settings (webhook URLs) at rest. Any string; a
    /// 256-bit key is derived from it. Without it, channel settings are stored as plain JSON.
    /// </summary>
    public string? SecretKey { get; set; }

    /// <summary>
    /// Internal targets that Slack, Teams and webhook channels may post to, separated by commas:
    /// CIDR ranges (10.20.0.0/16), addresses (192.168.1.5) or host names (chat.internal).
    /// Empty by default: loopback, private and link-local addresses are refused (SSRF protection).
    /// </summary>
    public string? AllowedPrivateTargets { get; set; }
}

/// <summary>Configuration section "Smtp" (email notifications). Email channels need Host and From.</summary>
public sealed class SmtpOptions
{
    public const string Section = "Smtp";

    public string? Host { get; set; }
    public int Port { get; set; } = 587;
    public string? UserName { get; set; }
    public string? Password { get; set; }
    public string? From { get; set; }

    /// <summary>auto (STARTTLS when offered, TLS on port 465), starttls, tls or none.</summary>
    public string Security { get; set; } = "auto";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(From);
}

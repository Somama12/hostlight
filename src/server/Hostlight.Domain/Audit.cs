namespace Hostlight.Domain;

/// <summary>
/// One administrative or security-relevant action for the audit log.
/// <see cref="Actor"/> and <see cref="ActorUserId"/> default to the signed-in user of the current request
/// (or "system"); management commands use <see cref="AuditActions.CliActor"/>. Set them when the actor is known otherwise, e.g. at sign-in.
/// </summary>
public sealed record AuditEntry(
    string Action,
    string? TargetType = null,
    string? TargetId = null,
    string? TargetName = null,
    IReadOnlyDictionary<string, string>? Details = null,
    string? Actor = null,
    Guid? ActorUserId = null);

/// <summary>Writes audit entries. Failures are logged and never fail the action being audited.</summary>
public interface IAuditLog
{
    Task RecordAsync(AuditEntry entry);
}

/// <summary>Audit action names: "<c>area.verb</c>", stable because operators filter and alert on them.</summary>
public static class AuditActions
{
    public const string CliActor = "cli";

    public const string SetupCompleted = "auth.setup";
    public const string SignedIn = "auth.sign_in";
    public const string SignInFailed = "auth.sign_in_failed";
    public const string SignInLocked = "auth.sign_in_locked";
    public const string SignedOut = "auth.sign_out";
    public const string PasswordChanged = "auth.password_changed";
    public const string UserRoleChanged = "user.role_changed";
    public const string UserCreated = "user.created";
    public const string UserDeleted = "user.deleted";
    public const string PasswordReset = "user.password_reset";
    public const string IngestKeyCreated = "ingest_key.created";
    public const string IngestKeyRevoked = "ingest_key.revoked";
    public const string EnrollmentTokenCreated = "enrollment_token.created";
    public const string AgentEnrolled = "agent.enrolled";
    public const string AgentRevoked = "agent.revoked";
    public const string AlertRuleCreated = "alert_rule.created";
    public const string AlertRuleUpdated = "alert_rule.updated";
    public const string AlertRuleDeleted = "alert_rule.deleted";
    public const string ChannelCreated = "channel.created";
    public const string ChannelUpdated = "channel.updated";
    public const string ChannelDeleted = "channel.deleted";
    public const string ChannelTested = "channel.tested";
    public const string SilenceCreated = "silence.created";
    public const string SilenceEnded = "silence.ended";
    public const string SettingChanged = "setting.changed";
}

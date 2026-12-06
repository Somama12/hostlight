using Microsoft.EntityFrameworkCore;

namespace Hostlight.Storage.Postgres;

/// <summary>Control-plane database (PostgreSQL). Schema changes go through EF Core migrations.</summary>
public sealed class HostlightDbContext(DbContextOptions<HostlightDbContext> options) : DbContext(options)
{
    public DbSet<EnrollmentToken> EnrollmentTokens => Set<EnrollmentToken>();
    public DbSet<Agent> Agents => Set<Agent>();
    public DbSet<IngestKey> IngestKeys => Set<IngestKey>();
    public DbSet<User> Users => Set<User>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<AlertRule> AlertRules => Set<AlertRule>();
    public DbSet<AlertInstance> AlertInstances => Set<AlertInstance>();
    public DbSet<AlertEvent> AlertEvents => Set<AlertEvent>();
    public DbSet<NotificationChannel> NotificationChannels => Set<NotificationChannel>();
    public DbSet<NotificationDelivery> NotificationDeliveries => Set<NotificationDelivery>();
    public DbSet<AlertSilence> AlertSilences => Set<AlertSilence>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<Setting> Settings => Set<Setting>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<EnrollmentToken>(e =>
        {
            e.ToTable("enrollment_tokens");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(64);
            e.Property(x => x.DisplayPrefix).HasMaxLength(32);
            e.Property(x => x.Description).HasMaxLength(256);
            e.HasIndex(x => x.TokenHash).IsUnique();
        });
        modelBuilder.Entity<Agent>(e =>
        {
            e.ToTable("agents");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(64);
            e.Property(x => x.MachineId).HasMaxLength(128);
            e.Property(x => x.HostName).HasMaxLength(255);
            e.Property(x => x.KeyDisplayPrefix).HasMaxLength(32);
            e.Property(x => x.AgentVersion).HasMaxLength(64);
            e.Property(x => x.OsType).HasMaxLength(32);
            e.Property(x => x.OsName).HasMaxLength(128);
            e.Property(x => x.OsVersion).HasMaxLength(64);
            e.Property(x => x.OsDescription).HasMaxLength(256);
            e.Property(x => x.KernelVersion).HasMaxLength(128);
            e.Property(x => x.Arch).HasMaxLength(32);
            e.Property(x => x.CpuModel).HasMaxLength(256);
            e.Property(x => x.LastStatus).HasColumnType("jsonb");
            e.HasIndex(x => x.KeyHash).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.MachineId }).IsUnique();
            e.HasOne<EnrollmentToken>().WithMany().HasForeignKey(x => x.EnrollmentTokenId).OnDelete(DeleteBehavior.SetNull);
        });
        modelBuilder.Entity<IngestKey>(e =>
        {
            e.ToTable("ingest_keys");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(64);
            e.Property(x => x.Name).HasMaxLength(128);
            e.Property(x => x.KeyDisplayPrefix).HasMaxLength(32);
            e.Property(x => x.CreatedBy).HasMaxLength(64);
            e.HasIndex(x => x.KeyHash).IsUnique();
        });
        modelBuilder.Entity<Setting>(e =>
        {
            e.ToTable("settings");
            e.HasKey(x => new { x.TenantId, x.Key });
            e.Property(x => x.TenantId).HasMaxLength(64);
            e.Property(x => x.Key).HasMaxLength(64);
            e.Property(x => x.Value).HasMaxLength(1024);
            e.Property(x => x.UpdatedBy).HasMaxLength(128);
        });
        modelBuilder.Entity<AuditEvent>(e =>
        {
            e.ToTable("audit_events");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).UseIdentityAlwaysColumn();
            e.Property(x => x.TenantId).HasMaxLength(64);
            e.Property(x => x.Actor).HasMaxLength(128);
            e.Property(x => x.IpAddress).HasMaxLength(64);
            e.Property(x => x.Action).HasMaxLength(64);
            e.Property(x => x.TargetType).HasMaxLength(32);
            e.Property(x => x.TargetId).HasMaxLength(64);
            e.Property(x => x.TargetName).HasMaxLength(256);
            e.Property(x => x.Details).HasColumnType("jsonb");
            e.HasIndex(x => new { x.TenantId, x.Id });
            e.HasIndex(x => x.At);
        });
        modelBuilder.Entity<User>(e =>
        {
            e.ToTable("users");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(64);
            e.Property(x => x.UserName).HasMaxLength(64);
            e.Property(x => x.DisplayName).HasMaxLength(128);
            e.Property(x => x.PasswordHash).HasMaxLength(512);
            e.Property(x => x.Role).HasMaxLength(16);
            e.HasIndex(x => new { x.TenantId, x.UserName }).IsUnique();
        });
        modelBuilder.Entity<UserSession>(e =>
        {
            e.ToTable("user_sessions");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(64);
            e.Property(x => x.UserAgent).HasMaxLength(256);
            e.Property(x => x.IpAddress).HasMaxLength(64);
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => x.UserId);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        ConfigureAlerting(modelBuilder);
    }

    private static void ConfigureAlerting(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AlertRule>(e =>
        {
            e.ToTable("alert_rules");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(64);
            e.Property(x => x.Name).HasMaxLength(128);
            e.Property(x => x.Description).HasMaxLength(1024);
            e.Property(x => x.Severity).HasMaxLength(16);
            e.Property(x => x.Signal).HasMaxLength(64);
            e.Property(x => x.Metric).HasMaxLength(255);
            e.Property(x => x.Query).HasMaxLength(1024);
            e.Property(x => x.Filters).HasColumnType("jsonb");
            e.Property(x => x.Aggregation).HasMaxLength(8);
            e.Property(x => x.Operator).HasMaxLength(8);
            e.Property(x => x.LastError).HasMaxLength(1024);
            e.HasIndex(x => new { x.TenantId, x.Name }).IsUnique();
        });
        modelBuilder.Entity<AlertInstance>(e =>
        {
            e.ToTable("alert_instances");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(64);
            e.Property(x => x.InstanceKey).HasMaxLength(512);
            e.Property(x => x.Labels).HasColumnType("jsonb");
            e.Property(x => x.State).HasMaxLength(16);
            e.Property(x => x.LastNotifiedState).HasMaxLength(16);
            e.HasIndex(x => new { x.RuleId, x.InstanceKey }).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.AgentId });
            e.HasOne<AlertRule>().WithMany().HasForeignKey(x => x.RuleId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<AlertEvent>(e =>
        {
            e.ToTable("alert_events");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(64);
            e.Property(x => x.RuleName).HasMaxLength(128);
            e.Property(x => x.Severity).HasMaxLength(16);
            e.Property(x => x.InstanceKey).HasMaxLength(512);
            e.Property(x => x.Labels).HasColumnType("jsonb");
            e.Property(x => x.FromState).HasMaxLength(16);
            e.Property(x => x.ToState).HasMaxLength(16);
            // History outlives rules: no foreign key, so deleting a rule keeps its past.
            e.HasIndex(x => new { x.TenantId, x.At, x.Id });
            e.HasIndex(x => new { x.TenantId, x.AgentId, x.At });
        });
        modelBuilder.Entity<NotificationChannel>(e =>
        {
            e.ToTable("notification_channels");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(64);
            e.Property(x => x.Name).HasMaxLength(128);
            e.Property(x => x.Type).HasMaxLength(16);
            e.Property(x => x.Config).HasMaxLength(8192);
            e.HasIndex(x => new { x.TenantId, x.Name }).IsUnique();
        });
        modelBuilder.Entity<NotificationDelivery>(e =>
        {
            e.ToTable("notification_deliveries");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(64);
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.Payload).HasColumnType("jsonb");
            e.Property(x => x.Status).HasMaxLength(16);
            e.Property(x => x.LastError).HasMaxLength(1024);
            e.HasIndex(x => new { x.Status, x.NextAttemptAt });
            e.HasIndex(x => new { x.TenantId, x.CreatedAt });
            e.HasOne<NotificationChannel>().WithMany().HasForeignKey(x => x.ChannelId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<AlertSilence>(e =>
        {
            e.ToTable("alert_silences");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(64);
            e.Property(x => x.Comment).HasMaxLength(512);
            e.Property(x => x.CreatedBy).HasMaxLength(64);
            e.HasIndex(x => new { x.TenantId, x.EndsAt });
            e.HasOne<AlertRule>().WithMany().HasForeignKey(x => x.RuleId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}

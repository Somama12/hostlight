using Microsoft.EntityFrameworkCore;

namespace Hostlight.Storage.Postgres;

/// <summary>Control-plane database (PostgreSQL). Schema changes go through EF Core migrations.</summary>
public sealed class HostlightDbContext(DbContextOptions<HostlightDbContext> options) : DbContext(options)
{
    public DbSet<EnrollmentToken> EnrollmentTokens => Set<EnrollmentToken>();
    public DbSet<Agent> Agents => Set<Agent>();
    public DbSet<User> Users => Set<User>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();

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
    }
}

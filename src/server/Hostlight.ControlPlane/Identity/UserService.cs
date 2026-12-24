using System.Text.RegularExpressions;
using Hostlight.Domain;
using Hostlight.Storage.Postgres;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hostlight.ControlPlane.Identity;

/// <summary>A user as shown to administrators. Never carries the password hash.</summary>
public sealed record UserView(Guid Id, string UserName, string DisplayName, string Role, DateTimeOffset CreatedAt, DateTimeOffset? LastLoginAt);

/// <summary>The signed-in user behind a valid session.</summary>
public sealed record SessionUser(Guid SessionId, Guid UserId, string UserName, string DisplayName, string Role, DateTimeOffset ExpiresAt);

/// <summary>A new session: the cookie value is returned once and only its hash is stored.</summary>
public sealed record NewSession(SessionUser User, string Token);

public abstract record LoginResult
{
    public sealed record Success(NewSession Session) : LoginResult;
    public sealed record InvalidCredentials : LoginResult;
    public sealed record LockedOut(DateTimeOffset Until) : LoginResult;
}

public abstract record SetupResult
{
    public sealed record Success(NewSession Session) : SetupResult;
    public sealed record WrongCode : SetupResult;
    public sealed record AlreadyDone : SetupResult;
    public sealed record Invalid(string Detail) : SetupResult;
}

public abstract record UserChangeResult
{
    public sealed record Success(UserView User) : UserChangeResult;
    public sealed record Invalid(string Detail) : UserChangeResult;
    public sealed record Conflict(string Detail) : UserChangeResult;
    public sealed record NotFound : UserChangeResult;
    public sealed record Unchanged : UserChangeResult;
}

public abstract record DemoSignInResult
{
    public sealed record Success(NewSession Session) : DemoSignInResult;
    /// <summary>A user with the demo name exists but is not a viewer: refuse rather than hand out admin rights.</summary>
    public sealed record NotAViewer : DemoSignInResult;
}

/// <summary>Thrown when PostgreSQL cannot be reached; endpoints answer 503.</summary>
public sealed class IdentityUnavailableException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// Local accounts, password sign-in, lockout and server-side sessions (ADR-016).
/// All lookups are scoped to the default tenant (ADR-008).
/// </summary>
public sealed partial class UserService(HostlightDbContext db, TimeProvider time, IOptions<AuthOptions> options, SetupCode setupCode,
    ILogger<UserService> logger, IOptions<DemoOptions> demo)
{
    /// <summary>Sessions are touched at most this often, so polling dashboards do not write on every request.</summary>
    public static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// PBKDF2-HMAC-SHA512 iterations: OWASP's 2023 recommendation (ASP.NET Core's default is 100,000).
    /// Hashes made with fewer iterations are upgraded at the next successful sign-in.
    /// </summary>
    public const int PasswordIterations = 210_000;

    // PBKDF2-HMAC-SHA512, 128-bit salt, 256-bit subkey (Identity V3 format).
    private static readonly PasswordHasher<User> Hasher = new(Microsoft.Extensions.Options.Options.Create(
        new PasswordHasherOptions { IterationCount = PasswordIterations }));
    // Verified for unknown user names so they take as long as wrong passwords.
    private static readonly Lazy<string> DummyHash = new(() => Hasher.HashPassword(null!, "hostlight-timing-equalizer"));
    private const long SetupLockKey = 0x486F73746C696768; // "Hostligh"

    private AuthOptions Options => options.Value;

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._@+\-]{1,63}$")]
    private static partial Regex UserNameRegex();

    public static string NormalizeUserName(string? userName) => (userName ?? "").Trim().ToLowerInvariant();

    /// <summary>Returns a message for the user, or null when the user name is acceptable.</summary>
    public static string? ValidateUserName(string normalized) =>
        UserNameRegex().IsMatch(normalized)
            ? null
            : "Use 2 to 64 characters for the user name: letters, digits and . _ @ + - (an email address works).";

    public async Task<bool> IsSetupRequiredAsync(CancellationToken ct = default) =>
        !await Guard(() => db.Users.AnyAsync(u => u.TenantId == Tenants.Default, ct)).ConfigureAwait(false);

    /// <summary>Creates the first administrator, once, and signs them in.</summary>
    public async Task<SetupResult> SetupAsync(string? code, string? userName, string? displayName, string? password,
        string? userAgent, string? ip, CancellationToken ct = default)
    {
        if (!setupCode.Matches(code))
        {
            return new SetupResult.WrongCode();
        }
        var name = NormalizeUserName(userName);
        if (Validate(name, password) is { } problem)
        {
            return new SetupResult.Invalid(problem);
        }
        return await Guard(async () =>
        {
            var strategy = db.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                // Serializes concurrent setup attempts so exactly one admin is created.
                await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({SetupLockKey})", ct).ConfigureAwait(false);
                if (await db.Users.AnyAsync(u => u.TenantId == Tenants.Default, ct).ConfigureAwait(false))
                {
                    return (SetupResult)new SetupResult.AlreadyDone();
                }
                var user = NewUser(name, displayName, password!, Roles.Admin);
                db.Users.Add(user);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                var session = await CreateSessionAsync(user, userAgent, ip, ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                logger.LogInformation("First-run setup complete: administrator {UserName} created", user.UserName);
                return new SetupResult.Success(session);
            }).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    public async Task<LoginResult> LoginAsync(string? userName, string? password, string? userAgent, string? ip, CancellationToken ct = default)
    {
        var name = NormalizeUserName(userName);
        return await Guard(async () =>
        {
            var user = name.Length == 0 ? null
                : await db.Users.SingleOrDefaultAsync(u => u.TenantId == Tenants.Default && u.UserName == name, ct).ConfigureAwait(false);
            if (user is null || string.IsNullOrEmpty(password))
            {
                Hasher.VerifyHashedPassword(null!, DummyHash.Value, password ?? "");
                return (LoginResult)new LoginResult.InvalidCredentials();
            }
            var now = time.GetUtcNow();
            if (user.LockoutUntil > now)
            {
                return new LoginResult.LockedOut(user.LockoutUntil.Value);
            }
            var verdict = Hasher.VerifyHashedPassword(user, user.PasswordHash, password);
            if (verdict == PasswordVerificationResult.Failed)
            {
                user.FailedLoginCount++;
                if (user.FailedLoginCount >= Options.LockoutThreshold)
                {
                    user.LockoutUntil = now + Options.LockoutDuration;
                    user.FailedLoginCount = 0;
                    logger.LogWarning("User {UserName} locked out until {Until:u} after {Count} failed sign-ins from {Ip}",
                        user.UserName, user.LockoutUntil, Options.LockoutThreshold, ip);
                }
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                return new LoginResult.InvalidCredentials();
            }
            if (verdict == PasswordVerificationResult.SuccessRehashNeeded)
            {
                user.PasswordHash = Hasher.HashPassword(user, password);
            }
            user.FailedLoginCount = 0;
            user.LockoutUntil = null;
            user.LastLoginAt = now;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new LoginResult.Success(await CreateSessionAsync(user, userAgent, ip, ct).ConfigureAwait(false));
        }).ConfigureAwait(false);
    }

    /// <summary>Resolves a session cookie value. Null when it is unknown, revoked or expired.</summary>
    /// <summary>
    /// Demo mode: signs a visitor in as the shared viewer account, creating it on first use
    /// with a random password nobody knows (so it cannot be signed into, locked or changed by
    /// password). Refuses if an account with that name exists with any role but viewer.
    /// </summary>
    public async Task<DemoSignInResult> DemoSignInAsync(string demoUserName, string demoDisplayName, string? userAgent, string? ip,
        CancellationToken ct = default)
    {
        var name = NormalizeUserName(demoUserName);
        return await Guard(async () =>
        {
            var user = await db.Users.SingleOrDefaultAsync(u => u.TenantId == Tenants.Default && u.UserName == name, ct).ConfigureAwait(false);
            if (user is null)
            {
                user = NewUser(name, demoDisplayName, Secrets.Generate("demo_"), Roles.Viewer);
                db.Users.Add(user);
                try
                {
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                    logger.LogInformation("Demo mode: created the shared viewer account {UserName}", name);
                }
                catch (DbUpdateException ex) when (PostgresErrors.IsUniqueViolation(ex))
                {
                    // Another visitor created it at the same moment.
                    db.Entry(user).State = EntityState.Detached;
                    user = await db.Users.SingleAsync(u => u.TenantId == Tenants.Default && u.UserName == name, ct).ConfigureAwait(false);
                }
            }
            if (user.Role != Roles.Viewer)
            {
                return (DemoSignInResult)new DemoSignInResult.NotAViewer();
            }
            user.LastLoginAt = time.GetUtcNow();
            var session = await CreateSessionAsync(user, userAgent, ip, ct).ConfigureAwait(false);
            return new DemoSignInResult.Success(session);
        }).ConfigureAwait(false);
    }

    public async Task<SessionUser?> ValidateSessionAsync(string? token, CancellationToken ct = default)
    {
        if (!Secrets.LooksLike(token, Secrets.SessionTokenPrefix))
        {
            return null;
        }
        var hash = Secrets.Hash(token!);
        return await Guard(async () =>
        {
            var row = await db.UserSessions
                .Where(s => s.TokenHash == hash && s.TenantId == Tenants.Default && s.RevokedAt == null)
                .Join(db.Users, s => s.UserId, u => u.Id, (s, u) => new { s.Id, s.LastSeenAt, s.ExpiresAt, User = u })
                .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            var now = time.GetUtcNow();
            if (row is null || now >= row.ExpiresAt || now - row.LastSeenAt >= Options.SessionIdleTimeout)
            {
                return null;
            }
            if (now - row.LastSeenAt >= TouchInterval)
            {
                await db.UserSessions.Where(s => s.Id == row.Id)
                    .ExecuteUpdateAsync(x => x.SetProperty(s => s.LastSeenAt, now), ct).ConfigureAwait(false);
            }
            return new SessionUser(row.Id, row.User.Id, row.User.UserName, row.User.DisplayName, row.User.Role, row.ExpiresAt);
        }).ConfigureAwait(false);
    }

    /// <summary>Ends a session (sign-out). Unknown tokens are ignored.</summary>
    public async Task RevokeSessionAsync(string? token, CancellationToken ct = default)
    {
        if (!Secrets.LooksLike(token, Secrets.SessionTokenPrefix))
        {
            return;
        }
        var hash = Secrets.Hash(token!);
        var now = time.GetUtcNow();
        await Guard(() => db.UserSessions.Where(s => s.TokenHash == hash && s.RevokedAt == null)
            .ExecuteUpdateAsync(x => x.SetProperty(s => s.RevokedAt, now), ct)).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<UserView>> ListAsync(CancellationToken ct = default)
    {
        var users = await Guard(() => db.Users.AsNoTracking().Where(u => u.TenantId == Tenants.Default)
            .OrderBy(u => u.UserName).ToListAsync(ct)).ConfigureAwait(false);
        return [.. users.Select(ToView)];
    }

    public async Task<UserChangeResult> CreateUserAsync(string? userName, string? displayName, string? password, string? role,
        CancellationToken ct = default)
    {
        var name = NormalizeUserName(userName);
        if (!Roles.IsValid(role))
        {
            return new UserChangeResult.Invalid($"Role must be one of: {string.Join(", ", Roles.All)}.");
        }
        if (Validate(name, password) is { } problem)
        {
            return new UserChangeResult.Invalid(problem);
        }
        var user = NewUser(name, displayName, password!, role!);
        db.Users.Add(user);
        try
        {
            await Guard(() => db.SaveChangesAsync(ct)).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (PostgresErrors.IsUniqueViolation(ex))
        {
            db.Entry(user).State = EntityState.Detached;
            return new UserChangeResult.Conflict($"A user named '{name}' already exists.");
        }
        logger.LogInformation("User {UserName} created with role {Role}", user.UserName, user.Role);
        return new UserChangeResult.Success(ToView(user));
    }

    /// <summary>Changes another user's role and revokes their sessions in the same transaction.</summary>
    public Task<UserChangeResult> ChangeRoleAsync(Guid id, Guid actingUserId, string? role, CancellationToken ct = default)
    {
        if (!Roles.IsValid(role))
        {
            return Task.FromResult<UserChangeResult>(new UserChangeResult.Invalid($"Role must be one of: {string.Join(", ", Roles.All)}."));
        }
        return EditMembershipAsync(async () =>
        {
            var user = await db.Users.SingleOrDefaultAsync(u => u.TenantId == Tenants.Default && u.Id == id, ct).ConfigureAwait(false);
            if (user is null) return new UserChangeResult.NotFound();
            if (user.Role == role) return new UserChangeResult.Unchanged();
            if (id == actingUserId) return new UserChangeResult.Conflict("You cannot demote yourself.");
            if (demo.Value.Enabled && user.UserName == NormalizeUserName(demo.Value.UserName))
            {
                return new UserChangeResult.Conflict("The public demo account must remain a viewer.");
            }
            if (await IsLastAdminAsync(user, ct).ConfigureAwait(false))
            {
                return new UserChangeResult.Conflict("You cannot demote the last administrator.");
            }
            user.Role = role!;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            var now = time.GetUtcNow();
            await db.UserSessions.Where(s => s.UserId == id && s.RevokedAt == null)
                .ExecuteUpdateAsync(x => x.SetProperty(s => s.RevokedAt, now), ct).ConfigureAwait(false);
            return new UserChangeResult.Success(ToView(user));
        }, ct);
    }

    private async Task<bool> IsLastAdminAsync(User user, CancellationToken ct) =>
        user.Role == Roles.Admin && !await db.Users.AnyAsync(u => u.TenantId == Tenants.Default
            && u.Id != user.Id && u.Role == Roles.Admin, ct).ConfigureAwait(false);

    // Role changes and deletions must observe each other's admin count.
    private Task<UserChangeResult> EditMembershipAsync(Func<Task<UserChangeResult>> edit, CancellationToken ct) =>
        Guard(() => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({SetupLockKey})", ct).ConfigureAwait(false);
            var result = await edit().ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return result;
        }));

    /// <summary>Deletes a user and their sessions. Refuses to delete yourself or the last administrator.</summary>
    public async Task<UserChangeResult> DeleteUserAsync(Guid id, Guid actingUserId, CancellationToken ct = default) =>
        await EditMembershipAsync(async () =>
        {
            if (id == actingUserId)
            {
                return (UserChangeResult)new UserChangeResult.Invalid("You cannot delete your own account.");
            }
            var user = await db.Users.SingleOrDefaultAsync(u => u.TenantId == Tenants.Default && u.Id == id, ct).ConfigureAwait(false);
            if (user is null)
            {
                return new UserChangeResult.NotFound();
            }
            if (await IsLastAdminAsync(user, ct).ConfigureAwait(false))
            {
                return new UserChangeResult.Invalid("You cannot delete the last administrator.");
            }
            db.Users.Remove(user);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            logger.LogInformation("User {UserName} deleted", user.UserName);
            return new UserChangeResult.Success(ToView(user));
        }, ct).ConfigureAwait(false);

    /// <summary>Changes the signed-in user's password after checking the current one; ends their other sessions.</summary>
    public async Task<UserChangeResult> ChangePasswordAsync(SessionUser who, string? currentPassword, string? newPassword, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(who);
        return await Guard(async () =>
        {
            var user = await db.Users.SingleOrDefaultAsync(u => u.TenantId == Tenants.Default && u.Id == who.UserId, ct).ConfigureAwait(false);
            if (user is null)
            {
                return (UserChangeResult)new UserChangeResult.NotFound();
            }
            if (string.IsNullOrEmpty(currentPassword) || Hasher.VerifyHashedPassword(user, user.PasswordHash, currentPassword) == PasswordVerificationResult.Failed)
            {
                return new UserChangeResult.Invalid("The current password is not correct.");
            }
            if (PasswordPolicy.Validate(newPassword, user.UserName) is { } problem)
            {
                return new UserChangeResult.Invalid(problem);
            }
            await SetPasswordCoreAsync(user, newPassword!, keepSessionId: who.SessionId, ct).ConfigureAwait(false);
            return new UserChangeResult.Success(ToView(user));
        }).ConfigureAwait(false);
    }

    /// <summary>Operator reset (CLI): sets the password, clears any lockout and ends all of the user's sessions.</summary>
    public async Task<UserChangeResult> ResetPasswordAsync(string? userName, string? newPassword, CancellationToken ct = default)
    {
        var name = NormalizeUserName(userName);
        return await Guard(async () =>
        {
            var user = await db.Users.SingleOrDefaultAsync(u => u.TenantId == Tenants.Default && u.UserName == name, ct).ConfigureAwait(false);
            if (user is null)
            {
                return (UserChangeResult)new UserChangeResult.NotFound();
            }
            if (PasswordPolicy.Validate(newPassword, user.UserName) is { } problem)
            {
                return new UserChangeResult.Invalid(problem);
            }
            await SetPasswordCoreAsync(user, newPassword!, keepSessionId: null, ct).ConfigureAwait(false);
            return new UserChangeResult.Success(ToView(user));
        }).ConfigureAwait(false);
    }

    private async Task SetPasswordCoreAsync(User user, string password, Guid? keepSessionId, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        user.PasswordHash = Hasher.HashPassword(user, password);
        user.PasswordChangedAt = now;
        user.FailedLoginCount = 0;
        user.LockoutUntil = null;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await db.UserSessions.Where(s => s.UserId == user.Id && s.RevokedAt == null && s.Id != keepSessionId)
            .ExecuteUpdateAsync(x => x.SetProperty(s => s.RevokedAt, now), ct).ConfigureAwait(false);
        logger.LogInformation("Password changed for {UserName}; other sessions ended", user.UserName);
    }

    private async Task<NewSession> CreateSessionAsync(User user, string? userAgent, string? ip, CancellationToken ct)
    {
        var token = Secrets.Generate(Secrets.SessionTokenPrefix);
        var now = time.GetUtcNow();
        var session = new UserSession
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenants.Default,
            UserId = user.Id,
            TokenHash = Secrets.Hash(token),
            CreatedAt = now,
            LastSeenAt = now,
            ExpiresAt = now + Options.SessionLifetime,
            UserAgent = Truncate(userAgent, 256),
            IpAddress = Truncate(ip, 64),
        };
        db.UserSessions.Add(session);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        // Housekeeping: drop this user's sessions that can no longer be used.
        var idleCutoff = now - Options.SessionIdleTimeout;
        await db.UserSessions.Where(s => s.UserId == user.Id && (s.ExpiresAt <= now || s.RevokedAt != null || s.LastSeenAt <= idleCutoff))
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        return new NewSession(new SessionUser(session.Id, user.Id, user.UserName, user.DisplayName, user.Role, session.ExpiresAt), token);
    }

    private User NewUser(string name, string? displayName, string password, string role)
    {
        var now = time.GetUtcNow();
        var user = new User
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenants.Default,
            UserName = name,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? name : Truncate(displayName.Trim(), 128)!,
            PasswordHash = "",
            Role = role,
            CreatedAt = now,
            PasswordChangedAt = now,
        };
        user.PasswordHash = Hasher.HashPassword(user, password);
        return user;
    }

    private static string? Validate(string name, string? password) => ValidateUserName(name) ?? PasswordPolicy.Validate(password, name);

    private static UserView ToView(User u) => new(u.Id, u.UserName, u.DisplayName, u.Role, u.CreatedAt, u.LastLoginAt);

    private static string? Truncate(string? s, int n) => s is null || s.Length <= n ? s : s[..n];

    private static async Task<T> Guard<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (PostgresErrors.IsUnavailable(ex))
        {
            throw new IdentityUnavailableException("PostgreSQL is unavailable: " + ex.Message, ex);
        }
    }
}

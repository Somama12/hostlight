using System.Globalization;
using Hostlight.ControlPlane;
using Hostlight.ControlPlane.Identity;
using Hostlight.Domain;

namespace Hostlight.Server;

/// <summary>Management commands, run inside the server container (docker compose exec).</summary>
internal static class Cli
{
    private const string Usage = """
        Usage:
            hostlight-server                                   Run the server
            hostlight-server healthcheck [url]                 Exit 0 if the server answers /healthz
            hostlight-server migrate                           Apply database migrations and exit
            hostlight-server enrollment-token create [--ttl 24h] [--max-uses N] [--description TEXT]
            hostlight-server agents list
            hostlight-server agents revoke <agent-id>
            hostlight-server ingest-keys list
            hostlight-server ingest-keys create <name>         Key for OpenTelemetry SDKs and Collectors (printed once)
            hostlight-server ingest-keys revoke <key-id>
            hostlight-server users list
            hostlight-server users create <user-name> [--role admin|viewer] [--display-name TEXT]   (password on stdin)
            hostlight-server users reset-password <user-name>                                     (password on stdin)
        """;

    public static bool IsCommand(string[] args) =>
        args.Length > 0 && args[0] is "migrate" or "enrollment-token" or "agents" or "ingest-keys" or "users" or "help" or "--help";

    public static async Task<int> RunAsync(string[] args, IServiceProvider services, TextWriter stdout, TextWriter stderr, TextReader? stdin = null)
    {
        try
        {
            switch (args)
            {
                case ["migrate"]:
                    await Startup.MigrateAsync(services, CancellationToken.None).ConfigureAwait(false);
                    await stdout.WriteLineAsync("Migrations applied.").ConfigureAwait(false);
                    return 0;
                case ["enrollment-token", "create", .. var rest]:
                    return await CreateTokenAsync(rest, services, stdout).ConfigureAwait(false);
                case ["agents", "list"]:
                    return await ListAgentsAsync(services, stdout).ConfigureAwait(false);
                case ["agents", "revoke", var id]:
                    await using (var scope = services.CreateAsyncScope())
                    {
                        if (!Guid.TryParse(id, out var guid) || !await scope.ServiceProvider.GetRequiredService<AgentService>().RevokeAsync(guid).ConfigureAwait(false))
                        {
                            await stderr.WriteLineAsync($"No active agent with id {id}.").ConfigureAwait(false);
                            return 1;
                        }
                    }
                    await AuditAsync(services, new AuditEntry(AuditActions.AgentRevoked, "agent", id)).ConfigureAwait(false);
                    await stdout.WriteLineAsync($"Agent {id} revoked. Its key stops working within {AgentAuthenticator.ValidTtl.TotalSeconds:0} s.").ConfigureAwait(false);
                    return 0;
                case ["ingest-keys", "list"]:
                    await using (var scope = services.CreateAsyncScope())
                    {
                        var keys = await scope.ServiceProvider.GetRequiredService<IngestKeyService>().ListAsync().ConfigureAwait(false);
                        await stdout.WriteLineAsync($"{"KEY ID",-36}  {"NAME",-32}  {"PREFIX",-12}  {"LAST USED (UTC)",-20}  STATUS").ConfigureAwait(false);
                        foreach (var k in keys)
                        {
                            var used = k.LastUsedAt?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "never";
                            await stdout.WriteLineAsync($"{k.Id,-36}  {Trim(k.Name, 32),-32}  {k.KeyPrefix,-12}  {used,-20}  {(k.RevokedAt is null ? "active" : "revoked")}").ConfigureAwait(false);
                        }
                    }
                    return 0;
                case ["ingest-keys", "create", var keyName]:
                    await using (var scope = services.CreateAsyncScope())
                    {
                        var (created, problem) = await scope.ServiceProvider.GetRequiredService<IngestKeyService>().CreateAsync(keyName, "cli").ConfigureAwait(false);
                        if (created is null)
                        {
                            await stderr.WriteLineAsync(problem).ConfigureAwait(false);
                            return 2;
                        }
                        await AuditAsync(services, IngestKeyEndpoints.KeyCreated(created.Key)).ConfigureAwait(false);
                        await stdout.WriteLineAsync($"Ingest key {created.Key.Id} created. Send it as 'Authorization: Bearer <key>'. It is shown only once.").ConfigureAwait(false);
                        await stdout.WriteLineAsync(created.Secret).ConfigureAwait(false);
                    }
                    return 0;
                case ["ingest-keys", "revoke", var keyId]:
                    await using (var scope = services.CreateAsyncScope())
                    {
                        if (!Guid.TryParse(keyId, out var guid)
                            || await scope.ServiceProvider.GetRequiredService<IngestKeyService>().RevokeAsync(guid).ConfigureAwait(false) is not { } revoked)
                        {
                            await stderr.WriteLineAsync($"No ingest key with id {keyId}.").ConfigureAwait(false);
                            return 1;
                        }
                        await AuditAsync(services, IngestKeyEndpoints.KeyRevoked(revoked)).ConfigureAwait(false);
                    }
                    await stdout.WriteLineAsync($"Ingest key {keyId} revoked. Other servers stop accepting it within {AgentAuthenticator.ValidTtl.TotalSeconds:0} s.").ConfigureAwait(false);
                    return 0;
                case ["users", "list"]:
                    return await ListUsersAsync(services, stdout).ConfigureAwait(false);
                case ["users", "create", var name, .. var opts]:
                    return await CreateUserAsync(name, opts, services, stdin ?? Console.In, stdout, stderr).ConfigureAwait(false);
                case ["users", "reset-password", var name]:
                    return await ResetPasswordAsync(name, services, stdin ?? Console.In, stdout, stderr).ConfigureAwait(false);
                default:
                    await stdout.WriteLineAsync(Usage).ConfigureAwait(false);
                    return args is ["help"] or ["--help"] ? 0 : 2;
            }
        }
        catch (ArgumentException ex)
        {
            await stderr.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return 2;
        }
    }

    private static async Task<int> CreateTokenAsync(string[] rest, IServiceProvider services, TextWriter stdout)
    {
        var ttl = TimeSpan.FromHours(24);
        int? maxUses = null;
        string? description = null;
        for (var i = 0; i < rest.Length; i++)
        {
            var value = i + 1 < rest.Length ? rest[i + 1] : throw new ArgumentException($"Missing value for {rest[i]}.");
            switch (rest[i])
            {
                case "--ttl": ttl = ParseDuration(value); break;
                case "--max-uses": maxUses = int.Parse(value, CultureInfo.InvariantCulture); break;
                case "--description": description = value; break;
                default: throw new ArgumentException($"Unknown option {rest[i]}.");
            }
            i++;
        }
        await using var scope = services.CreateAsyncScope();
        var (token, entity) = await scope.ServiceProvider.GetRequiredService<AgentService>()
            .CreateEnrollmentTokenAsync(ttl, maxUses, description).ConfigureAwait(false);
        await AuditAsync(services, new AuditEntry(AuditActions.EnrollmentTokenCreated, "enrollment_token", entity.Id.ToString(), description,
            new Dictionary<string, string>
            {
                ["expires_at"] = entity.ExpiresAt.ToString("O", CultureInfo.InvariantCulture),
                ["max_uses"] = maxUses?.ToString(CultureInfo.InvariantCulture) ?? "unlimited",
            })).ConfigureAwait(false);
        await stdout.WriteLineAsync(token).ConfigureAwait(false);
        await Console.Error.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
            $"Enrollment token created. Expires {entity.ExpiresAt:u}; max uses: {(maxUses?.ToString(CultureInfo.InvariantCulture) ?? "unlimited")}. It is shown only once.")).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ListAgentsAsync(IServiceProvider services, TextWriter stdout)
    {
        await using var scope = services.CreateAsyncScope();
        var agents = await scope.ServiceProvider.GetRequiredService<AgentService>().ListAsync().ConfigureAwait(false);
        await stdout.WriteLineAsync($"{"AGENT ID",-36}  {"HOST",-24}  {"OS",-28}  {"VERSION",-12}  {"LAST HEARTBEAT (UTC)",-20}  STATUS").ConfigureAwait(false);
        foreach (var a in agents)
        {
            var status = a.RevokedAt is not null ? "revoked" : "active";
            var hb = a.LastHeartbeatAt?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "never";
            await stdout.WriteLineAsync($"{a.Id,-36}  {Trim(a.HostName, 24),-24}  {Trim(a.OsDescription ?? "", 28),-28}  {Trim(a.AgentVersion ?? "", 12),-12}  {hb,-20}  {status}").ConfigureAwait(false);
        }
        return 0;
    }

    private static async Task<int> ListUsersAsync(IServiceProvider services, TextWriter stdout)
    {
        await using var scope = services.CreateAsyncScope();
        var users = await scope.ServiceProvider.GetRequiredService<UserService>().ListAsync().ConfigureAwait(false);
        await stdout.WriteLineAsync($"{"USER",-24}  {"ROLE",-8}  {"DISPLAY NAME",-24}  LAST SIGN-IN (UTC)").ConfigureAwait(false);
        foreach (var u in users)
        {
            var last = u.LastLoginAt?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "never";
            await stdout.WriteLineAsync($"{Trim(u.UserName, 24),-24}  {u.Role,-8}  {Trim(u.DisplayName, 24),-24}  {last}").ConfigureAwait(false);
        }
        return 0;
    }

    private static async Task<int> CreateUserAsync(string name, string[] opts, IServiceProvider services, TextReader stdin, TextWriter stdout, TextWriter stderr)
    {
        var role = Hostlight.Domain.Roles.Viewer;
        string? displayName = null;
        for (var i = 0; i < opts.Length; i++)
        {
            var value = i + 1 < opts.Length ? opts[i + 1] : throw new ArgumentException($"Missing value for {opts[i]}.");
            switch (opts[i])
            {
                case "--role": role = value; break;
                case "--display-name": displayName = value; break;
                default: throw new ArgumentException($"Unknown option {opts[i]}.");
            }
            i++;
        }
        var password = await ReadPasswordAsync(stdin).ConfigureAwait(false);
        await using var scope = services.CreateAsyncScope();
        switch (await scope.ServiceProvider.GetRequiredService<UserService>().CreateUserAsync(name, displayName, password, role).ConfigureAwait(false))
        {
            case UserChangeResult.Success s:
                await AuditAsync(services, IdentityEndpoints.UserCreated(s.User)).ConfigureAwait(false);
                await stdout.WriteLineAsync($"User {s.User.UserName} created with role {s.User.Role}.").ConfigureAwait(false);
                return 0;
            case UserChangeResult.Invalid r:
                await stderr.WriteLineAsync(r.Detail).ConfigureAwait(false);
                return 2;
            case UserChangeResult.Conflict c:
                await stderr.WriteLineAsync(c.Detail).ConfigureAwait(false);
                return 1;
            default:
                return 1;
        }
    }

    private static async Task<int> ResetPasswordAsync(string name, IServiceProvider services, TextReader stdin, TextWriter stdout, TextWriter stderr)
    {
        var password = await ReadPasswordAsync(stdin).ConfigureAwait(false);
        await using var scope = services.CreateAsyncScope();
        switch (await scope.ServiceProvider.GetRequiredService<UserService>().ResetPasswordAsync(name, password).ConfigureAwait(false))
        {
            case UserChangeResult.Success s:
                await AuditAsync(services, new AuditEntry(AuditActions.PasswordReset, "user", s.User.Id.ToString(), s.User.UserName)).ConfigureAwait(false);
                await stdout.WriteLineAsync($"Password reset for {s.User.UserName}; lockout cleared and all of their sessions ended.").ConfigureAwait(false);
                return 0;
            case UserChangeResult.Invalid r:
                await stderr.WriteLineAsync(r.Detail).ConfigureAwait(false);
                return 2;
            default:
                await stderr.WriteLineAsync($"No user named {name}.").ConfigureAwait(false);
                return 1;
        }
    }

    /// <summary>First line of stdin, so passwords never appear in the process list or shell history.</summary>
    private static async Task<string> ReadPasswordAsync(TextReader stdin)
    {
        if (!Console.IsInputRedirected)
        {
            await Console.Error.WriteAsync("Password: ").ConfigureAwait(false);
        }
        var line = await stdin.ReadLineAsync().ConfigureAwait(false);
        return line ?? throw new ArgumentException("Give the password on standard input, e.g. printf '%s\\n' \"$PASSWORD\" | hostlight-server users create alice");
    }

    private static Task AuditAsync(IServiceProvider services, AuditEntry entry) =>
        services.GetRequiredService<IAuditLog>().RecordAsync(entry with { Actor = AuditActions.CliActor });

    private static string Trim(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    public static async Task<int> HealthcheckAsync(string url)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var resp = await http.GetAsync(new Uri(url)).ConfigureAwait(false);
            return resp.IsSuccessStatusCode ? 0 : 1;
        }
        catch (HttpRequestException)
        {
            return 1;
        }
        catch (TaskCanceledException)
        {
            return 1;
        }
    }

    internal static TimeSpan ParseDuration(string s)
    {
        if (s.Length >= 2 && int.TryParse(s[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0)
        {
            switch (s[^1])
            {
                case 'm': return TimeSpan.FromMinutes(n);
                case 'h': return TimeSpan.FromHours(n);
                case 'd': return TimeSpan.FromDays(n);
                default: break;
            }
        }
        throw new ArgumentException($"Invalid duration '{s}'; use e.g. 30m, 24h or 7d.");
    }
}

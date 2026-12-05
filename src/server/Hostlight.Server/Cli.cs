using System.Globalization;
using Hostlight.ControlPlane;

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
        """;

    public static bool IsCommand(string[] args) =>
        args.Length > 0 && args[0] is "migrate" or "enrollment-token" or "agents" or "help" or "--help";

    public static async Task<int> RunAsync(string[] args, IServiceProvider services, TextWriter stdout, TextWriter stderr)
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
                    await stdout.WriteLineAsync($"Agent {id} revoked. Its key stops working within {AgentAuthenticator.ValidTtl.TotalSeconds:0} s.").ConfigureAwait(false);
                    return 0;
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

using System.Net.Http.Headers;
using Hostlight.Domain;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Hostlight.ControlPlane;

/// <summary>
/// Resolves agent keys to principals. Results are cached (60 s for valid keys,
/// 10 s for invalid ones) so ingestion does not query PostgreSQL per request and
/// keeps working through short PostgreSQL outages (system-design.md section 14).
/// A revoked key therefore stops working within 60 s.
/// </summary>
public sealed class AgentAuthenticator(IServiceScopeFactory scopes, IMemoryCache cache)
{
    public static readonly TimeSpan ValidTtl = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan InvalidTtl = TimeSpan.FromSeconds(10);

    private sealed record Entry(IngestPrincipal? Principal);

    /// <summary>Authenticates "Bearer &lt;key&gt;". Returns null when the key is missing, malformed or unknown.</summary>
    public async Task<IngestPrincipal?> AuthenticateAsync(string? authorizationHeader, CancellationToken ct)
    {
        var key = ParseBearer(authorizationHeader);
        if (key is null || !Secrets.LooksLike(key, Secrets.AgentKeyPrefix))
        {
            return null;
        }
        var hash = Secrets.Hash(key);
        var cacheKey = "agent-key:" + Convert.ToHexString(hash);
        if (cache.TryGetValue(cacheKey, out Entry? hit) && hit is not null)
        {
            return hit.Principal;
        }
        await using var scope = scopes.CreateAsyncScope();
        var agent = await scope.ServiceProvider.GetRequiredService<AgentService>().FindByKeyHashAsync(hash, ct).ConfigureAwait(false);
        var entry = new Entry(agent is null ? null : new IngestPrincipal(agent.TenantId, agent.Id));
        cache.Set(cacheKey, entry, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = entry.Principal is null ? InvalidTtl : ValidTtl, Size = 1 });
        return entry.Principal;
    }

    public static string? ParseBearer(string? header)
    {
        if (string.IsNullOrEmpty(header) || !AuthenticationHeaderValue.TryParse(header, out var v))
        {
            return null;
        }
        return string.Equals(v.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ? v.Parameter : null;
    }
}

using System.Net.Http.Headers;
using Hostlight.Domain;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Hostlight.ControlPlane;

/// <summary>
/// Resolves agent keys (hlak_) and ingest keys (hlik_) to principals. Results are cached (60 s for valid keys,
/// 10 s for invalid ones) so ingestion does not query PostgreSQL per request and
/// keeps working through short PostgreSQL outages (system-design.md section 14).
/// A revoked agent key therefore stops working within 60 s; a revoked ingest key at once on the
/// server that revoked it (<see cref="IngestKeyService.RevokeAsync"/>) and within 60 s elsewhere.
/// </summary>
public sealed class AgentAuthenticator(IServiceScopeFactory scopes, IMemoryCache cache)
{
    public static readonly TimeSpan ValidTtl = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan InvalidTtl = TimeSpan.FromSeconds(10);

    private sealed record Entry(IngestPrincipal? Principal);

    public static string CacheKey(byte[] hash) => "agent-key:" + Convert.ToHexString(hash);

    /// <summary>Authenticates "Bearer &lt;key&gt;". Returns null when the key is missing, malformed or unknown.</summary>
    public async Task<IngestPrincipal?> AuthenticateAsync(string? authorizationHeader, CancellationToken ct)
    {
        var key = ParseBearer(authorizationHeader);
        var isAgent = key is not null && Secrets.LooksLike(key, Secrets.AgentKeyPrefix);
        if (key is null || (!isAgent && !Secrets.LooksLike(key, Secrets.IngestKeyPrefix)))
        {
            return null;
        }
        var hash = Secrets.Hash(key);
        var cacheKey = CacheKey(hash);
        if (cache.TryGetValue(cacheKey, out Entry? hit) && hit is not null)
        {
            return hit.Principal;
        }
        await using var scope = scopes.CreateAsyncScope();
        IngestPrincipal? principal;
        if (isAgent)
        {
            var agent = await scope.ServiceProvider.GetRequiredService<AgentService>().FindByKeyHashAsync(hash, ct).ConfigureAwait(false);
            principal = agent is null ? null : IngestPrincipal.ForAgent(agent.TenantId, agent.Id);
        }
        else
        {
            var ik = await scope.ServiceProvider.GetRequiredService<IngestKeyService>().UseAsync(hash, ct).ConfigureAwait(false);
            principal = ik is null ? null : IngestPrincipal.ForIngestKey(ik.TenantId, ik.Id);
        }
        var entry = new Entry(principal);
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

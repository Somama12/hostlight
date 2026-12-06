using Hostlight.Domain;
using Hostlight.Storage.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Hostlight.ControlPlane;

public sealed record IngestKeyView(Guid Id, string Name, string KeyPrefix, string? CreatedBy, DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt, DateTimeOffset? RevokedAt);

/// <summary>Returned once, when the key is created.</summary>
public sealed record CreatedIngestKey(IngestKeyView Key, string Secret);

/// <summary>Ingest keys for OpenTelemetry SDKs and Collectors (write-only, revocable, hashed at rest).</summary>
public sealed class IngestKeyService(HostlightDbContext db, TimeProvider time, IMemoryCache cache)
{
    public const int MaxActiveKeys = 100;

    public async Task<IReadOnlyList<IngestKeyView>> ListAsync(CancellationToken ct = default) =>
        [.. (await db.IngestKeys.AsNoTracking().Where(k => k.TenantId == Tenants.Default).OrderBy(k => k.RevokedAt != null).ThenBy(k => k.Name)
            .ToListAsync(ct).ConfigureAwait(false)).Select(View)];

    /// <summary>Creates a key. Returns null and a message when the name is invalid or too many keys exist.</summary>
    public async Task<(CreatedIngestKey? Created, string? Problem)> CreateAsync(string? name, string? createdBy, CancellationToken ct = default)
    {
        name = name?.Trim() ?? "";
        if (name.Length is 0 or > 128)
        {
            return (null, "Give the key a name of 1 to 128 characters, e.g. the application or Collector that uses it.");
        }
        if (await db.IngestKeys.CountAsync(k => k.TenantId == Tenants.Default && k.RevokedAt == null, ct).ConfigureAwait(false) >= MaxActiveKeys)
        {
            return (null, $"There are already {MaxActiveKeys} active keys. Revoke unused ones first.");
        }
        var secret = Secrets.Generate(Secrets.IngestKeyPrefix);
        var key = new IngestKey
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenants.Default,
            Name = name,
            KeyHash = Secrets.Hash(secret),
            KeyDisplayPrefix = Secrets.Display(secret),
            CreatedBy = createdBy is { Length: > 64 } ? createdBy[..64] : createdBy,
            CreatedAt = time.GetUtcNow(),
        };
        db.IngestKeys.Add(key);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return (new CreatedIngestKey(View(key), secret), null);
    }

    /// <summary>Revokes a key and returns it (null when no key has this id). It stops working on this server at once (the cached lookup is dropped).</summary>
    public async Task<IngestKeyView?> RevokeAsync(Guid id, CancellationToken ct = default)
    {
        var key = await db.IngestKeys.SingleOrDefaultAsync(k => k.Id == id && k.TenantId == Tenants.Default, ct).ConfigureAwait(false);
        if (key is null)
        {
            return null;
        }
        if (key.RevokedAt is null)
        {
            key.RevokedAt = time.GetUtcNow();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        cache.Remove(AgentAuthenticator.CacheKey(key.KeyHash));
        return View(key);
    }

    /// <summary>Finds an active key by hash and records when it was used.</summary>
    public async Task<IngestKey?> UseAsync(byte[] keyHash, CancellationToken ct = default)
    {
        var key = await db.IngestKeys.SingleOrDefaultAsync(k => k.KeyHash == keyHash && k.RevokedAt == null, ct).ConfigureAwait(false);
        if (key is not null)
        {
            key.LastUsedAt = time.GetUtcNow();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        return key;
    }

    private static IngestKeyView View(IngestKey k) => new(k.Id, k.Name, k.KeyDisplayPrefix, k.CreatedBy, k.CreatedAt, k.LastUsedAt, k.RevokedAt);
}

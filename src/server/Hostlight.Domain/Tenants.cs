namespace Hostlight.Domain;

/// <summary>
/// Tenant identifiers. The MVP has one tenant per installation, but every table
/// carries a tenant id from day one (ADR-008).
/// </summary>
public static class Tenants
{
    /// <summary>The tenant used by single-tenant installations.</summary>
    public const string Default = "default";
}

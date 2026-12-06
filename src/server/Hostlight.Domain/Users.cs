namespace Hostlight.Domain;

/// <summary>
/// User roles (system-design.md section 9, ADR-016). The MVP ships <c>admin</c>
/// and <c>viewer</c>; <c>editor</c> arrives with the first thing users can edit
/// (dashboards, alert rules).
/// </summary>
public static class Roles
{
    /// <summary>Everything, including managing users.</summary>
    public const string Admin = "admin";

    /// <summary>Read-only access to hosts and metrics.</summary>
    public const string Viewer = "viewer";

    public static readonly IReadOnlyList<string> All = [Admin, Viewer];

    public static bool IsValid(string? role) => role is Admin or Viewer;
}

/// <summary>Authorization policy names used on endpoints.</summary>
public static class AuthPolicies
{
    /// <summary>Any signed-in user (admin or viewer).</summary>
    public const string Viewer = "hostlight:viewer";

    /// <summary>Administrators only.</summary>
    public const string Admin = "hostlight:admin";
}

namespace Hostlight.ControlPlane.Identity;

/// <summary>Sign-in and session settings (configuration section <c>Auth</c>).</summary>
public sealed class AuthOptions
{
    public const string Section = "Auth";

    /// <summary>A session ends after this long without a request.</summary>
    public TimeSpan SessionIdleTimeout { get; set; } = TimeSpan.FromHours(12);

    /// <summary>A session ends this long after sign-in, whatever the activity.</summary>
    public TimeSpan SessionLifetime { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// Marks the session cookie <c>Secure</c>. Null (default) marks it when the request
    /// arrived over HTTPS. Set true when TLS ends at a reverse proxy in front of the server.
    /// </summary>
    public bool? SecureCookie { get; set; }

    /// <summary>Consecutive failed sign-ins that lock an account.</summary>
    public int LockoutThreshold { get; set; } = 5;

    public TimeSpan LockoutDuration { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Fixed first-run setup code. Leave empty (default) to generate a random one at
    /// start-up and print it to the server log. Meant for automated installs and tests.
    /// </summary>
    public string? SetupCode { get; set; }
}

/// <summary>
/// Public read-only demo (configuration section <c>Demo</c>). When enabled, the sign-in page
/// offers a button that signs the visitor in as a viewer with no password. Viewers cannot
/// change anything (the API enforces it), so this is safe to expose on a demo instance.
/// Never enable it on a server that holds real data.
/// </summary>
public sealed class DemoOptions
{
    public const string Section = "Demo";

    public bool Enabled { get; set; }

    /// <summary>The shared viewer account demo visitors are signed in as. Created when missing.</summary>
    public string UserName { get; set; } = "demo";

    public string DisplayName { get; set; } = "Demo visitor";
}

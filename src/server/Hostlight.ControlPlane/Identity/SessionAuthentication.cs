using System.Security.Claims;
using System.Text.Encodings.Web;
using Hostlight.Domain;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hostlight.ControlPlane.Identity;

/// <summary>
/// Authenticates browser requests by the opaque session cookie, checked against
/// the <c>user_sessions</c> table on every request (ADR-016). Challenges answer
/// 401 problem details (never a redirect: the SPA decides where to go), 403 for
/// a missing role, and 503 when PostgreSQL cannot be reached, so an outage is
/// not mistaken for a sign-out.
/// </summary>
public sealed class SessionAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder, UserService users)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "HostlightSession";
    public const string CookieName = "hostlight_session";
    public const string SessionIdClaim = "hostlight:sid";
    private const string UnavailableItem = "hostlight:auth-unavailable";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = Request.Cookies[CookieName];
        if (string.IsNullOrEmpty(token))
        {
            return AuthenticateResult.NoResult();
        }
        SessionUser? user;
        try
        {
            user = await users.ValidateSessionAsync(token, Context.RequestAborted).ConfigureAwait(false);
        }
        catch (IdentityUnavailableException ex)
        {
            Context.Items[UnavailableItem] = true;
            return AuthenticateResult.Fail(ex);
        }
        return user is null
            ? AuthenticateResult.Fail("The session is invalid, expired or signed out.")
            : AuthenticateResult.Success(new AuthenticationTicket(ToPrincipal(user), SchemeName));
    }

    public static ClaimsPrincipal ToPrincipal(SessionUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, user.UserId.ToString("D")),
            new Claim(ClaimTypes.Name, user.UserName),
            new Claim(ClaimTypes.GivenName, user.DisplayName),
            new Claim(ClaimTypes.Role, user.Role),
            new Claim(SessionIdClaim, user.SessionId.ToString("D")),
            new Claim(ClaimTypes.Expiration, user.ExpiresAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture)),
        ], SchemeName, ClaimTypes.Name, ClaimTypes.Role);
        return new ClaimsPrincipal(identity);
    }

    /// <summary>The session user of an authenticated principal.</summary>
    public static SessionUser? FromPrincipal(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (principal.Identity?.IsAuthenticated != true
            || !Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)
            || !Guid.TryParse(principal.FindFirstValue(SessionIdClaim), out var sessionId))
        {
            return null;
        }
        _ = DateTimeOffset.TryParse(principal.FindFirstValue(ClaimTypes.Expiration), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var expires);
        return new SessionUser(sessionId, userId, principal.Identity.Name ?? "", principal.FindFirstValue(ClaimTypes.GivenName) ?? "",
            principal.FindFirstValue(ClaimTypes.Role) ?? Roles.Viewer, expires);
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (Context.Items.ContainsKey(UnavailableItem))
        {
            Response.Headers.RetryAfter = "10";
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Service unavailable",
                detail: "Sign-in cannot be checked because the user database (PostgreSQL) is unavailable.").ExecuteAsync(Context);
        }
        if (Request.Cookies.ContainsKey(CookieName))
        {
            Response.Cookies.Delete(CookieName, new CookieOptions { Path = "/" });
        }
        return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Sign-in required",
            detail: "Sign in to use this API.").ExecuteAsync(Context);
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) =>
        Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Forbidden",
            detail: "Your role does not allow this. Ask an administrator.").ExecuteAsync(Context);
}

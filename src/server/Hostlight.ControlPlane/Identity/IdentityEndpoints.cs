using Hostlight.Domain;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace Hostlight.ControlPlane.Identity;

public sealed record UserInfo(Guid Id, string UserName, string DisplayName, string Role);
/// <param name="Demo">True on a public demo instance: the sign-in page offers a password-free viewer sign-in.</param>
public sealed record SessionResponse(bool SetupRequired, UserInfo? User, bool Demo = false);
public sealed record SetupRequest(string? SetupCode, string? UserName, string? DisplayName, string? Password);
public sealed record LoginRequest(string? UserName, string? Password);
public sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);
public sealed record CreateUserRequest(string? UserName, string? DisplayName, string? Password, string? Role);
public sealed record ChangeRoleRequest(string? Role);
public sealed record UserListResponse(IReadOnlyList<UserView> Users);

/// <summary>
/// Sign-in, first-run setup and user management (ADR-016). Every state-changing
/// request must carry <see cref="ClientHeader"/>: browsers cannot add it to a
/// cross-site request without a CORS preflight, which this server never grants,
/// so it complements the SameSite=Strict cookie against CSRF.
/// </summary>
public static class IdentityEndpoints
{
    public const string AuthRateLimitPolicy = "auth";
    public const string ClientHeader = "X-Hostlight-Client";

    public static IEndpointRouteBuilder MapIdentityEndpoints(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/v1/auth").AddEndpointFilter(RequireClientHeader).AddEndpointFilter(MapUnavailable);
        auth.MapGet("/session", GetSessionAsync);
        auth.MapPost("/setup", SetupAsync).RequireRateLimiting(AuthRateLimitPolicy);
        auth.MapPost("/login", LoginAsync).RequireRateLimiting(AuthRateLimitPolicy);
        auth.MapPost("/logout", LogoutAsync);
        auth.MapPost("/demo", DemoSignInAsync).RequireRateLimiting(AuthRateLimitPolicy);
        auth.MapPost("/password", ChangePasswordAsync).RequireAuthorization(AuthPolicies.Viewer).RequireRateLimiting(AuthRateLimitPolicy);

        var users = app.MapGroup("/api/v1/users").RequireAuthorization(AuthPolicies.Admin)
            .AddEndpointFilter(RequireClientHeader).AddEndpointFilter(MapUnavailable);
        users.MapGet("", async (UserService svc, CancellationToken ct) => Results.Ok(new UserListResponse(await svc.ListAsync(ct).ConfigureAwait(false))));
        users.MapPost("", CreateUserAsync);
        users.MapPut("/{id:guid}/role", ChangeRoleAsync);
        users.MapDelete("/{id:guid}", DeleteUserAsync);
        return app;
    }

    private static async Task<IResult> GetSessionAsync(HttpContext http, UserService svc, IOptions<DemoOptions> demo, CancellationToken ct)
    {
        var result = await http.AuthenticateAsync(SessionAuthenticationHandler.SchemeName).ConfigureAwait(false);
        if (result.Failure is IdentityUnavailableException ex)
        {
            throw new IdentityUnavailableException(ex.Message, ex);
        }
        var user = result.Succeeded ? SessionAuthenticationHandler.FromPrincipal(result.Principal) : null;
        if (user is null && http.Request.Cookies.ContainsKey(SessionAuthenticationHandler.CookieName))
        {
            DeleteCookie(http);
        }
        var setupRequired = user is null && await svc.IsSetupRequiredAsync(ct).ConfigureAwait(false);
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new SessionResponse(setupRequired, user is null ? null : Info(user), demo.Value.Enabled));
    }

    private static async Task<IResult> SetupAsync(HttpContext http, SetupRequest req, UserService svc, IOptions<AuthOptions> options, IAuditLog audit,
        CancellationToken ct)
    {
        var result = await svc.SetupAsync(req.SetupCode, req.UserName, req.DisplayName, req.Password,
            UserAgent(http), Ip(http), ct).ConfigureAwait(false);
        switch (result)
        {
            case SetupResult.Success s:
                await audit.RecordAsync(new AuditEntry(AuditActions.SetupCompleted, "user", s.Session.User.UserId.ToString(), s.Session.User.UserName,
                    Actor: s.Session.User.UserName, ActorUserId: s.Session.User.UserId)).ConfigureAwait(false);
                SetCookie(http, s.Session, options.Value);
                return Results.Ok(new SessionResponse(false, Info(s.Session.User)));
            case SetupResult.WrongCode:
                return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Wrong setup code",
                    detail: "The setup code does not match. Show it on the server with: sudo hostlight setup-code (Docker Compose: docker compose logs server | grep 'setup code').");
            case SetupResult.AlreadyDone:
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Setup already done",
                    detail: "An administrator already exists. Sign in instead.");
            case SetupResult.Invalid i:
                return Invalid(i.Detail);
            default:
                throw new InvalidOperationException("Unexpected setup result.");
        }
    }

    private static async Task<IResult> LoginAsync(HttpContext http, LoginRequest req, UserService svc, IOptions<AuthOptions> options, IAuditLog audit,
        CancellationToken ct)
    {
        var result = await svc.LoginAsync(req.UserName, req.Password, UserAgent(http), Ip(http), ct).ConfigureAwait(false);
        // Failed attempts record the name as typed (normalized), which may not be an existing user.
        var attempted = UserService.NormalizeUserName(req.UserName) is { Length: > 0 } n ? n : "(empty)";
        await audit.RecordAsync(result switch
        {
            LoginResult.Success s => new AuditEntry(AuditActions.SignedIn, Actor: s.Session.User.UserName, ActorUserId: s.Session.User.UserId),
            LoginResult.LockedOut => new AuditEntry(AuditActions.SignInLocked, Actor: attempted),
            _ => new AuditEntry(AuditActions.SignInFailed, Actor: attempted),
        }).ConfigureAwait(false);
        switch (result)
        {
            case LoginResult.Success s:
                SetCookie(http, s.Session, options.Value);
                return Results.Ok(new SessionResponse(false, Info(s.Session.User)));
            case LoginResult.LockedOut l:
                http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling((l.Until - DateTimeOffset.UtcNow).TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Account locked",
                    detail: "Too many failed sign-ins. Try again in a few minutes, or ask an administrator to reset the password.");
            default:
                return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Sign-in failed",
                    detail: "The user name or password is not correct.");
        }
    }

    /// <summary>Demo mode only: signs the visitor in as the shared read-only viewer. Not recorded in the audit log, which it would flood.</summary>
    private static async Task<IResult> DemoSignInAsync(HttpContext http, UserService svc, IOptions<DemoOptions> demo, IOptions<AuthOptions> options,
        CancellationToken ct)
    {
        if (!demo.Value.Enabled)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not a demo",
                detail: "This server is not running in demo mode.");
        }
        var result = await svc.DemoSignInAsync(demo.Value.UserName, demo.Value.DisplayName, UserAgent(http), Ip(http), ct).ConfigureAwait(false);
        switch (result)
        {
            case DemoSignInResult.Success s:
                SetCookie(http, s.Session, options.Value);
                return Results.Ok(new SessionResponse(false, Info(s.Session.User), true));
            default:
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Demo account misconfigured",
                    detail: $"The account '{demo.Value.UserName}' exists but is not a viewer, so it is not used for demo sign-ins.");
        }
    }

    private static async Task<IResult> LogoutAsync(HttpContext http, UserService svc, IAuditLog audit, CancellationToken ct)
    {
        var result = await http.AuthenticateAsync(SessionAuthenticationHandler.SchemeName).ConfigureAwait(false);
        if (result.Succeeded && SessionAuthenticationHandler.FromPrincipal(result.Principal) is { } who)
        {
            await audit.RecordAsync(new AuditEntry(AuditActions.SignedOut, Actor: who.UserName, ActorUserId: who.UserId)).ConfigureAwait(false);
        }
        await svc.RevokeSessionAsync(http.Request.Cookies[SessionAuthenticationHandler.CookieName], ct).ConfigureAwait(false);
        DeleteCookie(http);
        return Results.NoContent();
    }

    private static async Task<IResult> ChangePasswordAsync(HttpContext http, ChangePasswordRequest req, UserService svc, IAuditLog audit, CancellationToken ct)
    {
        var who = SessionAuthenticationHandler.FromPrincipal(http.User)!;
        var result = await svc.ChangePasswordAsync(who, req.CurrentPassword, req.NewPassword, ct).ConfigureAwait(false);
        if (result is UserChangeResult.Success)
        {
            await audit.RecordAsync(new AuditEntry(AuditActions.PasswordChanged, "user", who.UserId.ToString(), who.UserName)).ConfigureAwait(false);
        }
        return result switch
        {
            UserChangeResult.Success => Results.NoContent(),
            UserChangeResult.Invalid i => Invalid(i.Detail),
            _ => Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Sign-in required", detail: "Your account no longer exists."),
        };
    }

    private static async Task<IResult> CreateUserAsync(CreateUserRequest req, UserService svc, IAuditLog audit, CancellationToken ct)
    {
        var result = await svc.CreateUserAsync(req.UserName, req.DisplayName, req.Password, req.Role, ct).ConfigureAwait(false);
        if (result is UserChangeResult.Success created)
        {
            await audit.RecordAsync(UserCreated(created.User)).ConfigureAwait(false);
        }
        return result switch
        {
            UserChangeResult.Success s => Results.Created($"/api/v1/users/{s.User.Id}", s.User),
            UserChangeResult.Conflict c => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "User exists", detail: c.Detail),
            UserChangeResult.Invalid i => Invalid(i.Detail),
            _ => throw new InvalidOperationException("Unexpected result."),
        };
    }

    public static AuditEntry UserCreated(UserView u) =>
        new(AuditActions.UserCreated, "user", u.Id.ToString(), u.UserName, new Dictionary<string, string> { ["role"] = u.Role });

    private static async Task<IResult> ChangeRoleAsync(HttpContext http, Guid id, ChangeRoleRequest req, UserService svc, IAuditLog audit, CancellationToken ct)
    {
        var who = SessionAuthenticationHandler.FromPrincipal(http.User)!;
        var result = await svc.ChangeRoleAsync(id, who.UserId, req.Role, ct).ConfigureAwait(false);
        if (result is UserChangeResult.Success changed)
        {
            await audit.RecordAsync(new AuditEntry(AuditActions.UserRoleChanged, "user", id.ToString(), changed.User.UserName,
                new Dictionary<string, string> { ["role"] = changed.User.Role })).ConfigureAwait(false);
        }
        return result switch
        {
            UserChangeResult.Success or UserChangeResult.Unchanged => Results.NoContent(),
            UserChangeResult.Invalid i => Invalid(i.Detail),
            UserChangeResult.Conflict c => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Cannot change role", detail: c.Detail),
            UserChangeResult.NotFound => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "User not found"),
            _ => throw new InvalidOperationException("Unexpected result."),
        };
    }

    private static async Task<IResult> DeleteUserAsync(HttpContext http, Guid id, UserService svc, IAuditLog audit, CancellationToken ct)
    {
        var who = SessionAuthenticationHandler.FromPrincipal(http.User)!;
        var result = await svc.DeleteUserAsync(id, who.UserId, ct).ConfigureAwait(false);
        if (result is UserChangeResult.Success deleted)
        {
            await audit.RecordAsync(new AuditEntry(AuditActions.UserDeleted, "user", deleted.User.Id.ToString(), deleted.User.UserName)).ConfigureAwait(false);
        }
        return result switch
        {
            UserChangeResult.Success => Results.NoContent(),
            UserChangeResult.NotFound => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "User not found", detail: "No user has this id."),
            UserChangeResult.Invalid i => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Cannot delete user", detail: i.Detail),
            _ => throw new InvalidOperationException("Unexpected result."),
        };
    }

    /// <summary>Endpoint filter: refuses state-changing requests without <see cref="ClientHeader"/> (CSRF, ADR-016).</summary>
    public static async ValueTask<object?> RequireClientHeader(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var req = ctx.HttpContext.Request;
        if (!HttpMethods.IsGet(req.Method) && !HttpMethods.IsHead(req.Method) && string.IsNullOrEmpty(req.Headers[ClientHeader]))
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Missing client header",
                detail: $"State-changing requests must send the {ClientHeader} header.");
        }
        return await next(ctx).ConfigureAwait(false);
    }

    public static async ValueTask<object?> MapUnavailable(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        try
        {
            return await next(ctx).ConfigureAwait(false);
        }
        catch (IdentityUnavailableException)
        {
            ctx.HttpContext.Response.Headers.RetryAfter = "10";
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Service unavailable",
                detail: "The user database (PostgreSQL) is unavailable. Try again shortly.");
        }
    }

    private static void SetCookie(HttpContext http, NewSession session, AuthOptions options) =>
        http.Response.Cookies.Append(SessionAuthenticationHandler.CookieName, session.Token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = options.SecureCookie ?? http.Request.IsHttps,
            Path = "/",
            Expires = session.User.ExpiresAt,
            IsEssential = true,
        });

    private static void DeleteCookie(HttpContext http) =>
        http.Response.Cookies.Delete(SessionAuthenticationHandler.CookieName, new CookieOptions { Path = "/", SameSite = SameSiteMode.Strict, HttpOnly = true });

    private static UserInfo Info(SessionUser u) => new(u.UserId, u.UserName, u.DisplayName, u.Role);

    private static IResult Invalid(string detail) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid request", detail: detail);

    private static string? UserAgent(HttpContext http) => http.Request.Headers.UserAgent.ToString() is { Length: > 0 } ua ? ua : null;

    private static string? Ip(HttpContext http) => http.Connection.RemoteIpAddress?.ToString();
}

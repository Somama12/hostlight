using Hostlight.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Hostlight.ControlPlane;

public sealed record EnrollRequest(string? Token, string? AgentVersion, HostInfo? Host);
public sealed record EnrollResponse(Guid AgentId, string AgentKey);
public sealed record HeartbeatRequest(string? AgentVersion, HostInfo? Host, AgentStatus? Status);

/// <summary>Agent control API (enrollment and heartbeats, docs/api/README.md).</summary>
public static class AgentEndpoints
{
    public const string EnrollRateLimitPolicy = "agent-enroll";

    public static IEndpointRouteBuilder MapAgentEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/v1/agents");

        g.MapPost("/enroll", async (EnrollRequest req, AgentService svc, IAuditLog audit, CancellationToken ct) =>
        {
            var result = await svc.EnrollAsync(req.Token, req.Host, req.AgentVersion, ct).ConfigureAwait(false);
            if (result is EnrollResult.Success enrolled)
            {
                // The actor is the agent itself; the token it used is in the details.
                await audit.RecordAsync(new AuditEntry(AuditActions.AgentEnrolled, "agent", enrolled.AgentId.ToString(), req.Host?.HostName,
                    new Dictionary<string, string> { ["agent_version"] = req.AgentVersion ?? "" }, Actor: "agent")).ConfigureAwait(false);
            }
            return result switch
            {
                EnrollResult.Success s => Results.Ok(new EnrollResponse(s.AgentId, s.AgentKey)),
                EnrollResult.InvalidRequest r => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid enrollment request", detail: r.Detail),
                _ => Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized", detail: "The enrollment token is invalid, expired, revoked or used up."),
            };
        }).RequireRateLimiting(EnrollRateLimitPolicy);

        g.MapPost("/heartbeat", async (HttpContext http, HeartbeatRequest req, AgentAuthenticator auth, AgentService svc, CancellationToken ct) =>
        {
            var principal = await auth.AuthenticateAsync(http.Request.Headers.Authorization, ct).ConfigureAwait(false);
            if (principal is null || !await svc.HeartbeatAsync(principal, req.Host, req.AgentVersion, req.Status, ct).ConfigureAwait(false))
            {
                return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized", detail: "The agent key is invalid or revoked.");
            }
            return Results.NoContent();
        });
        return app;
    }
}

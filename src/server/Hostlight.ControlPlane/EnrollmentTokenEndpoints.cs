using System.Globalization;
using Hostlight.ControlPlane.Identity;
using Hostlight.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Hostlight.ControlPlane;

public sealed record CreateEnrollmentTokenRequest(int? TtlHours, int? MaxUses, string? Description);
public sealed record CreateEnrollmentTokenResponse(Guid Id, string Token, DateTimeOffset ExpiresAt, int? MaxUses);

/// <summary>
/// Admin API that creates enrollment tokens for the dashboard's "Add host" dialog:
/// <c>POST /api/v1/enrollment-tokens</c>. The token is returned once and only its
/// hash is stored, as with <c>hostlight-server enrollment-token create</c>.
/// </summary>
public static class EnrollmentTokenEndpoints
{
    public const int DefaultTtlHours = 24;
    public const int DefaultMaxUses = 10;

    public static IEndpointRouteBuilder MapEnrollmentTokenEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/v1/enrollment-tokens").RequireAuthorization(AuthPolicies.Admin)
            .AddEndpointFilter(IdentityEndpoints.RequireClientHeader).AddEndpointFilter(IdentityEndpoints.MapUnavailable);
        g.MapPost("", async Task<IResult> (CreateEnrollmentTokenRequest req, HttpContext http, AgentService svc, IAuditLog audit, CancellationToken ct) =>
        {
            var hours = req.TtlHours ?? DefaultTtlHours;
            var maxUses = req.MaxUses ?? DefaultMaxUses;
            var description = string.IsNullOrWhiteSpace(req.Description) ? null : req.Description.Trim();
            if (hours < 1 || TimeSpan.FromHours(hours) > AgentService.MaxTokenLifetime)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid enrollment token",
                    detail: string.Create(CultureInfo.InvariantCulture, $"ttl_hours must be between 1 and {AgentService.MaxTokenLifetime.TotalHours:0}."));
            }
            if (maxUses is < 1 or > 1000)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid enrollment token",
                    detail: "max_uses must be between 1 and 1000.");
            }
            if (description is { Length: > 200 })
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid enrollment token",
                    detail: "description must be at most 200 characters.");
            }
            var (token, entity) = await svc.CreateEnrollmentTokenAsync(TimeSpan.FromHours(hours), maxUses, description, ct).ConfigureAwait(false);
            await audit.RecordAsync(new AuditEntry(AuditActions.EnrollmentTokenCreated, "enrollment_token", entity.Id.ToString(), description,
                new Dictionary<string, string>
                {
                    ["expires_at"] = entity.ExpiresAt.ToString("O", CultureInfo.InvariantCulture),
                    ["max_uses"] = maxUses.ToString(CultureInfo.InvariantCulture),
                })).ConfigureAwait(false);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Created((string?)null, new CreateEnrollmentTokenResponse(entity.Id, token, entity.ExpiresAt, maxUses));
        });
        return app;
    }
}

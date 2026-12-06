using Hostlight.ControlPlane.Identity;
using Hostlight.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Hostlight.ControlPlane;

public sealed record IngestKeyListResponse(IReadOnlyList<IngestKeyView> Keys);
public sealed record CreateIngestKeyRequest(string? Name);
public sealed record CreateIngestKeyResponse(IngestKeyView Key, string Secret);

/// <summary>Admin API for ingest keys: <c>/api/v1/ingest-keys</c>.</summary>
public static class IngestKeyEndpoints
{
    public static IEndpointRouteBuilder MapIngestKeyEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/v1/ingest-keys").RequireAuthorization(AuthPolicies.Admin)
            .AddEndpointFilter(IdentityEndpoints.RequireClientHeader).AddEndpointFilter(IdentityEndpoints.MapUnavailable);
        g.MapGet("", async (IngestKeyService svc, CancellationToken ct) =>
            Results.Ok(new IngestKeyListResponse(await svc.ListAsync(ct).ConfigureAwait(false))));
        g.MapPost("", async Task<IResult> (CreateIngestKeyRequest req, HttpContext http, IngestKeyService svc, IAuditLog audit, CancellationToken ct) =>
        {
            var (created, problem) = await svc.CreateAsync(req.Name, http.User.Identity?.Name, ct).ConfigureAwait(false);
            if (created is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid ingest key", detail: problem);
            }
            await audit.RecordAsync(KeyCreated(created.Key)).ConfigureAwait(false);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Created($"/api/v1/ingest-keys/{created.Key.Id}", new CreateIngestKeyResponse(created.Key, created.Secret));
        });
        g.MapDelete("/{id:guid}", async Task<IResult> (Guid id, IngestKeyService svc, IAuditLog audit, CancellationToken ct) =>
        {
            if (await svc.RevokeAsync(id, ct).ConfigureAwait(false) is not { } revoked)
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Ingest key not found", detail: "No ingest key has this id.");
            }
            await audit.RecordAsync(KeyRevoked(revoked)).ConfigureAwait(false);
            return Results.NoContent();
        });
        return app;
    }

    public static AuditEntry KeyCreated(IngestKeyView k) =>
        new(AuditActions.IngestKeyCreated, "ingest_key", k.Id.ToString(), k.Name, new Dictionary<string, string> { ["key_prefix"] = k.KeyPrefix });

    public static AuditEntry KeyRevoked(IngestKeyView k) => new(AuditActions.IngestKeyRevoked, "ingest_key", k.Id.ToString(), k.Name);
}

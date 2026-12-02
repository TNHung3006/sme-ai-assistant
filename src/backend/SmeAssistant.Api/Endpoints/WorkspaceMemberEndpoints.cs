using SmeAssistant.Modules.IdentityTenancy.Authorization;
using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.Modules.IdentityTenancy.Services;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Api.Endpoints;

public static class WorkspaceMemberEndpoints
{
    public static IEndpointRouteBuilder MapWorkspaceMemberEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/workspace")
            .RequireAuthorization(PolicyNames.OwnerOnly);

        group.MapPost("/invitations", async (
            InviteMemberRequest request,
            ITenantContext tenantContext,
            IWorkspaceMemberService service,
            CancellationToken ct) =>
        {
            if (!tenantContext.TenantId.HasValue)
            {
                return Results.Forbid();
            }

            var result = await service.InviteMemberAsync(tenantContext.TenantId.Value, request.Email, request.Role, ct)
                .ConfigureAwait(false);
            if (result.IsFailure || result.Value is null)
            {
                return result.ToHttpProblem();
            }

            return Results.Created($"/api/v1/workspace/invitations/{result.Value.Id}", result.Value);
        });

        group.MapGet("/members", async (
            ITenantContext tenantContext,
            IWorkspaceMemberService service,
            CancellationToken ct) =>
        {
            if (!tenantContext.TenantId.HasValue)
            {
                return Results.Forbid();
            }

            var members = await service.ListMembersAsync(tenantContext.TenantId.Value, ct).ConfigureAwait(false);
            return Results.Ok(members);
        });

        group.MapPatch("/members/{membershipId:guid}/role", async (
            Guid membershipId,
            UpdateMemberRoleRequest request,
            ITenantContext tenantContext,
            IWorkspaceMemberService service,
            CancellationToken ct) =>
        {
            if (!tenantContext.TenantId.HasValue)
            {
                return Results.Forbid();
            }

            var result = await service.UpdateMemberRoleAsync(tenantContext.TenantId.Value, membershipId, request.Role, ct)
                .ConfigureAwait(false);
            return result.IsFailure || result.Value is null
                ? result.ToHttpProblem()
                : Results.Ok(result.Value);
        });

        group.MapDelete("/members/{membershipId:guid}", async (
            Guid membershipId,
            ITenantContext tenantContext,
            IWorkspaceMemberService service,
            CancellationToken ct) =>
        {
            if (!tenantContext.TenantId.HasValue)
            {
                return Results.Forbid();
            }

            var result = await service.RevokeMemberAsync(tenantContext.TenantId.Value, membershipId, ct)
                .ConfigureAwait(false);
            return result.IsFailure
                ? result.ToHttpProblem()
                : Results.NoContent();
        });

        return app;
    }
}

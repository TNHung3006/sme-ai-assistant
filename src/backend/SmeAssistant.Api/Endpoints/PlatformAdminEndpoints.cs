using SmeAssistant.Modules.IdentityTenancy.Authorization;
using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.Modules.IdentityTenancy.Services;

namespace SmeAssistant.Api.Endpoints;

public static class PlatformAdminEndpoints
{
    public static IEndpointRouteBuilder MapPlatformAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/admin/tenants")
            .RequireAuthorization(PolicyNames.PlatformAdminOnly);

        group.MapPost("/", async (
            ProvisionTenantRequest request,
            IPlatformAdminService service,
            CancellationToken ct) =>
        {
            var result = await service.ProvisionTenantAsync(request, ct).ConfigureAwait(false);
            if (result.IsFailure || result.Value is null)
            {
                return result.ToHttpProblem();
            }

            return Results.Created($"/api/v1/admin/tenants/{result.Value.Tenant.Id}", result.Value);
        });

        group.MapGet("/", async (IPlatformAdminService service, CancellationToken ct) =>
        {
            var tenants = await service.ListTenantsAsync(ct).ConfigureAwait(false);
            return Results.Ok(tenants);
        });

        group.MapPatch("/{id:guid}/quota", async (
            Guid id,
            UpdateTenantQuotaRequest request,
            IPlatformAdminService service,
            CancellationToken ct) =>
        {
            var result = await service.UpdateTenantQuotaAsync(id, request.MonthlyTokenQuota, ct).ConfigureAwait(false);
            return result.IsFailure || result.Value is null
                ? result.ToHttpProblem()
                : Results.Ok(result.Value);
        });

        group.MapPatch("/{id:guid}/status", async (
            Guid id,
            SetTenantActiveRequest request,
            IPlatformAdminService service,
            CancellationToken ct) =>
        {
            var result = await service.SetTenantActiveAsync(id, request.IsActive, ct).ConfigureAwait(false);
            return result.IsFailure || result.Value is null
                ? result.ToHttpProblem()
                : Results.Ok(result.Value);
        });

        return app;
    }
}

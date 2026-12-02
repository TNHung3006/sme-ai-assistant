using SmeAssistant.Modules.IdentityTenancy.Authorization;
using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.Modules.IdentityTenancy.Services;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Api.Endpoints;

public static class ApiSyncKeyEndpoints
{
    public static IEndpointRouteBuilder MapApiSyncKeyEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/workspace/api-keys")
            .RequireAuthorization(PolicyNames.OwnerOnly);

        group.MapPost("/", async (
            CreateApiSyncKeyRequest request,
            ITenantContext tenantContext,
            IApiSyncKeyService service,
            CancellationToken ct) =>
        {
            if (!tenantContext.TenantId.HasValue)
            {
                return Results.Forbid();
            }

            var result = await service.CreateKeyAsync(tenantContext.TenantId.Value, request, ct)
                .ConfigureAwait(false);
            return result.ToCreatedOrProblem(created => $"/api/v1/workspace/api-keys/{created.Id}");
        });

        group.MapGet("/", async (
            ITenantContext tenantContext,
            IApiSyncKeyService service,
            CancellationToken ct) =>
        {
            if (!tenantContext.TenantId.HasValue)
            {
                return Results.Forbid();
            }

            var keys = await service.ListKeysAsync(tenantContext.TenantId.Value, ct).ConfigureAwait(false);
            return Results.Ok(keys);
        });

        group.MapDelete("/{id:guid}", async (
            Guid id,
            ITenantContext tenantContext,
            IApiSyncKeyService service,
            CancellationToken ct) =>
        {
            if (!tenantContext.TenantId.HasValue)
            {
                return Results.Forbid();
            }

            var result = await service.RevokeKeyAsync(tenantContext.TenantId.Value, id, ct).ConfigureAwait(false);
            return result.ToNoContentOrProblem();
        });

        return app;
    }
}

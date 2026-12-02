using Microsoft.AspNetCore.Mvc;
using SmeAssistant.Modules.AiAgent.Services;
using SmeAssistant.Modules.IdentityTenancy.Authorization;

namespace SmeAssistant.Api.Endpoints;

public static class AiUsageEndpoints
{
    public static IEndpointRouteBuilder MapAiUsageEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/workspace/ai-usage", async (
            [FromQuery] string? month,
            IAiUsageQueryService usageQuery,
            CancellationToken ct) =>
            (await usageQuery.GetWorkspaceUsageAsync(month, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.OwnerOnly);

        app.MapGet("/api/v1/admin/ai-usage", async (
            [FromQuery] string? month,
            IAiUsageQueryService usageQuery,
            CancellationToken ct) =>
            (await usageQuery.GetPlatformUsageAsync(month, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.PlatformAdminOnly);

        return app;
    }
}

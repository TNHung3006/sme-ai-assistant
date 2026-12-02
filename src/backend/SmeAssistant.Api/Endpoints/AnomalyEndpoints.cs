using Microsoft.AspNetCore.Mvc;
using SmeAssistant.Modules.AnomalyAutomation.Contracts;
using SmeAssistant.Modules.AnomalyAutomation.Services;
using SmeAssistant.Modules.IdentityTenancy.Authorization;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Api.Endpoints;

public static class AnomalyEndpoints
{
    public static IEndpointRouteBuilder MapAnomalyEndpoints(this IEndpointRouteBuilder app)
    {
        var anomalies = app.MapGroup("/api/v1/anomalies")
            .RequireAuthorization(PolicyNames.WorkspaceMember);

        anomalies.MapGet("/", async (
            [FromQuery] string? status,
            [FromQuery] string? severity,
            [FromQuery] string? ruleCode,
            IAnomalyManagementService service,
            CancellationToken ct) =>
            (await service.ListAnomaliesAsync(new AnomalyListFilter(status, severity, ruleCode), ct).ConfigureAwait(false))
                .ToOkOrProblem());

        anomalies.MapPost("/{id:guid}/acknowledge", async (
            Guid id,
            IAnomalyManagementService service,
            CancellationToken ct) =>
            (await service.AcknowledgeAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem());

        anomalies.MapPost("/{id:guid}/resolve", async (
            Guid id,
            IAnomalyManagementService service,
            CancellationToken ct) =>
            (await service.ResolveAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem());

        anomalies.MapPost("/{id:guid}/snooze", async (
            Guid id,
            [FromBody] SnoozeAnomalyRequest? request,
            IAnomalyManagementService service,
            CancellationToken ct) =>
            (await service.SnoozeAsync(id, request?.Days ?? 7, ct).ConfigureAwait(false)).ToOkOrProblem());

        anomalies.MapGet("/rules", async (
            IAnomalyManagementService service,
            CancellationToken ct) =>
            (await service.ListRulesAsync(ct).ConfigureAwait(false)).ToOkOrProblem());

        anomalies.MapPut("/rules/{ruleType}", async (
            string ruleType,
            [FromBody] UpdateAlertRuleRequest request,
            IAnomalyManagementService service,
            CancellationToken ct) =>
            (await service.UpdateRuleAsync(ruleType, request, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.OwnerOnly);

        anomalies.MapPost("/run-now", async (
            ITenantContext tenantContext,
            IAnomalyScannerOrchestrator orchestrator,
            CancellationToken ct) =>
        {
            if (!tenantContext.TenantId.HasValue)
            {
                return Results.Json(
                    new { code = "TENANT_CONTEXT_MISSING", message = "Workspace tenant context is required." },
                    statusCode: StatusCodes.Status403Forbidden);
            }

            var result = await orchestrator.RunForTenantAsync(tenantContext.TenantId.Value, ct).ConfigureAwait(false);
            return Results.Ok(result);
        }).RequireAuthorization(PolicyNames.OwnerOnly);

        app.MapGet("/api/v1/dashboard/summary", async (
            IDashboardSummaryService summaryService,
            CancellationToken ct) =>
            (await summaryService.GetSummaryAsync(ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.WorkspaceMember);

        return app;
    }
}

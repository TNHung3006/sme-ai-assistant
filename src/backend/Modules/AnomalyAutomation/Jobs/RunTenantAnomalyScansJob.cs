using Hangfire;
using SmeAssistant.Modules.AnomalyAutomation.Contracts;
using SmeAssistant.Modules.AnomalyAutomation.Services;
using SmeAssistant.SharedKernel.Diagnostics;

namespace SmeAssistant.Modules.AnomalyAutomation.Jobs;

/// <summary>
/// Hangfire job executing deterministic zero-LLM anomaly scans across active tenants or for a single tenant.
/// </summary>
public sealed class RunTenantAnomalyScansJob
{
    public const string RecurringJobId = "anomaly-deterministic-scans";

    private readonly IAnomalyScannerOrchestrator _orchestrator;

    public RunTenantAnomalyScansJob(IAnomalyScannerOrchestrator orchestrator)
    {
        ArgumentNullException.ThrowIfNull(orchestrator);
        _orchestrator = orchestrator;
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task<int> ExecuteAllTenantsAsync(CancellationToken ct = default)
    {
        using var activity = SmeAssistantDiagnostics.ActivitySource.StartActivity("Hangfire.RunAllTenantAnomalyScans");
        return await _orchestrator.RunForAllActiveTenantsAsync(ct).ConfigureAwait(false);
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task<AnomalyScanRunResult> ExecuteForTenantAsync(Guid tenantId, CancellationToken ct = default)
    {
        using var activity = SmeAssistantDiagnostics.ActivitySource.StartActivity("Hangfire.RunTenantAnomalyScans");
        activity?.SetTag("tenant.id", tenantId);
        return await _orchestrator.RunForTenantAsync(tenantId, ct).ConfigureAwait(false);
    }
}

using Hangfire;
using SmeAssistant.Modules.AnomalyAutomation.Contracts;
using SmeAssistant.Modules.AnomalyAutomation.Services;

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
    public Task<int> ExecuteAllTenantsAsync(CancellationToken ct = default)
        => _orchestrator.RunForAllActiveTenantsAsync(ct);

    [AutomaticRetry(Attempts = 0)]
    public Task<AnomalyScanRunResult> ExecuteForTenantAsync(Guid tenantId, CancellationToken ct = default)
        => _orchestrator.RunForTenantAsync(tenantId, ct);
}

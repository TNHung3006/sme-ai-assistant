using Hangfire;
using SmeAssistant.Modules.AnomalyAutomation.Services;

namespace SmeAssistant.Modules.AnomalyAutomation.Jobs;

/// <summary>
/// Hangfire job executing an approved action proposal idempotently.
/// </summary>
public sealed class ExecuteProposalJob
{
    private readonly IApprovalWorkflowService _workflowService;

    public ExecuteProposalJob(IApprovalWorkflowService workflowService)
    {
        ArgumentNullException.ThrowIfNull(workflowService);
        _workflowService = workflowService;
    }

    [AutomaticRetry(Attempts = 3, DelaysInSeconds = [10, 30, 60])]
    public Task ExecuteAsync(Guid tenantId, Guid proposalId, CancellationToken ct = default)
        => _workflowService.ExecuteApprovedProposalAsync(tenantId, proposalId, ct);
}

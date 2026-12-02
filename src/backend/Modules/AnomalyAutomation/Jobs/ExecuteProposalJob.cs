using Hangfire;
using SmeAssistant.Modules.AnomalyAutomation.Services;
using SmeAssistant.SharedKernel.Diagnostics;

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

    /// <summary>
    /// Executes an approved proposal once. Hangfire automatic retries are disabled
    /// (<c>Attempts = 0</c>) because <see cref="IApprovalWorkflowService.ExecuteApprovedProposalAsync"/>
    /// intentionally records <c>Failed</c> on the execution receipt and proposal for external
    /// side effects (e.g., email delivery or purchase request creation) and requires explicit
    /// human recovery via <c>POST /api/v1/approvals/{id}/retry</c> with a fresh idempotency key
    /// to guarantee at-most-once execution even after network timeouts.
    /// </summary>
    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteAsync(Guid tenantId, Guid proposalId, CancellationToken ct = default)
    {
        using var activity = SmeAssistantDiagnostics.ActivitySource.StartActivity("Hangfire.ExecuteProposal");
        activity?.SetTag("tenant.id", tenantId);
        activity?.SetTag("proposal.id", proposalId);
        await _workflowService.ExecuteApprovedProposalAsync(tenantId, proposalId, ct).ConfigureAwait(false);
    }
}

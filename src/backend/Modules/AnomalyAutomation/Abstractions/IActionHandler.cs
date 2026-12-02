using SmeAssistant.SharedKernel.Common;

namespace SmeAssistant.Modules.AnomalyAutomation.Abstractions;

public sealed record ActionHandlerContext(
    Guid TenantId,
    Guid ProposalId,
    string ActionType,
    string Title,
    string Summary,
    string PayloadJson,
    string ExecutionIdempotencyKey,
    Guid? ApprovedByUserId,
    string? ApprovedByRole);

public sealed record ActionExecutionOutcome(
    string? ExternalReference,
    string? ResultJson);

/// <summary>
/// Executes a single approved HITL action type idempotently.
/// </summary>
public interface IActionHandler
{
    string ActionType { get; }
    Task<Result<ActionExecutionOutcome>> ExecuteAsync(ActionHandlerContext context, CancellationToken ct = default);
}

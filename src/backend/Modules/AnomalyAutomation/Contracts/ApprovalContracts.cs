using System.Text.Json;

namespace SmeAssistant.Modules.AnomalyAutomation.Contracts;

public sealed record ApprovalProposalDto(
    Guid Id,
    Guid TenantId,
    string ActionType,
    string Title,
    string Summary,
    string PayloadJson,
    string Source,
    Guid? SourceReferenceId,
    string Status,
    string RequiredApproverRole,
    bool IsEscalated,
    DateTimeOffset ExpiresAt,
    Guid? RequestedByUserId,
    Guid? ApprovedByUserId,
    DateTimeOffset? ApprovedAt,
    Guid? RejectedByUserId,
    DateTimeOffset? RejectedAt,
    string? RejectionReason,
    DateTimeOffset? ExecutedAt,
    string? ExecutionResultJson,
    string? FailureReason,
    int RetryCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed class ApproveProposalRequest
{
    public JsonElement? EditedPayload { get; set; }
    public JsonElement? Payload { get; set; }
    public string? PayloadJson { get; set; }
}

public sealed record RejectProposalRequest(string Reason);

public sealed record ApprovalListFilter(
    string? Status = null,
    string? ActionType = null);

public sealed record AuditLogDto(
    Guid Id,
    Guid TenantId,
    Guid? ActorUserId,
    string ActorType,
    string Action,
    string EntityType,
    string? EntityId,
    string? PayloadBeforeJson,
    string? PayloadAfterJson,
    string? IpAddress,
    DateTimeOffset OccurredAt,
    DateTimeOffset CreatedAt);

public sealed record AuditLogFilter(
    Guid? TenantId = null,
    string? Action = null,
    string? EntityType = null,
    string? ActorType = null,
    int Page = 1,
    int PageSize = 50);

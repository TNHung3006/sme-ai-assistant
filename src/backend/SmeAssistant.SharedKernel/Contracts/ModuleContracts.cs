using SmeAssistant.SharedKernel.Common;

namespace SmeAssistant.SharedKernel.Contracts;

public static class WorkspaceRoles
{
    public const string Owner = "Owner";
    public const string Accountant = "Accountant";
    public const string WarehouseManager = "WarehouseManager";
    public const string SalesStaff = "SalesStaff";
}

public static class SystemRoles
{
    public const string PlatformAdmin = "PlatformAdmin";
    public const string User = "User";
}

public sealed record AuditEntry(
    Guid? TenantId,
    Guid? ActorUserId,
    string ActorType,
    string Action,
    string EntityType,
    string? EntityId = null,
    string? PayloadBeforeJson = null,
    string? PayloadAfterJson = null,
    string? IpAddress = null,
    DateTimeOffset? OccurredAt = null);

public interface IAuditWriter
{
    Task WriteAsync(AuditEntry entry, CancellationToken ct = default);
}

public sealed record QuotaCheckResult(
    bool IsAllowed,
    long MonthlyTokenQuota,
    long UsedTokensThisMonth,
    double UsageRatio,
    string? BlockReason = null);

public sealed record AiUsageRecord(
    Guid TenantId,
    Guid? UserId,
    string OperationType,
    string ModelName,
    int PromptTokens,
    int CompletionTokens,
    int EmbeddingTokens,
    decimal EstimatedCostUsd);

public interface IQuotaService
{
    Task<QuotaCheckResult> CheckAvailableAsync(Guid tenantId, CancellationToken ct = default);
    Task RecordUsageAsync(AiUsageRecord record, CancellationToken ct = default);
    Task ResumePausedDocumentsAsync(Guid tenantId, CancellationToken ct = default);
}

public sealed record NotificationMessage(
    Guid TenantId,
    IReadOnlyList<string> TargetRoles,
    string Title,
    string Body,
    string Category,
    string Severity = "Info",
    string? ReferenceType = null,
    Guid? ReferenceId = null,
    bool SendEmail = false);

public interface INotificationDispatcher
{
    Task DispatchAsync(NotificationMessage message, CancellationToken ct = default);
}

public sealed record CreateProposalRequest(
    Guid TenantId,
    string ActionType,
    string Title,
    string Summary,
    string PayloadJson,
    string Source,
    Guid? SourceReferenceId = null,
    Guid? RequestedByUserId = null);

public interface IApprovalQueueService
{
    Task<Result<Guid>> CreateProposalAsync(CreateProposalRequest request, CancellationToken ct = default);
}

public sealed record ActiveAnomalySummary(
    Guid Id,
    string RuleCode,
    string Severity,
    string Title,
    string Description,
    string Status,
    DateTimeOffset DetectedAt,
    string? SuggestedActionType = null);

public interface IAnomalyQueryService
{
    Task<IReadOnlyList<ActiveAnomalySummary>> GetActiveAnomaliesAsync(Guid tenantId, string role, CancellationToken ct = default);
}

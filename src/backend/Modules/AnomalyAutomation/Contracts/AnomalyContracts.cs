using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.AnomalyAutomation.Contracts;

public sealed record AnomalyDto(
    Guid Id,
    Guid TenantId,
    string RuleCode,
    string DedupKey,
    string Severity,
    string Title,
    string Description,
    string Status,
    DateTimeOffset? SnoozedUntil,
    DateTimeOffset DetectedAt,
    DateTimeOffset? AcknowledgedAt,
    Guid? AcknowledgedByUserId,
    DateTimeOffset? ResolvedAt,
    Guid? ResolvedByUserId,
    IReadOnlyList<string> VisibleRoles,
    string? SuggestedActionType,
    Guid? SuggestedProposalId,
    string? EntityType,
    Guid? EntityId,
    string MetadataJson,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record AnomalyListFilter(
    string? Status = null,
    string? Severity = null,
    string? RuleCode = null);

public sealed record SnoozeAnomalyRequest(int Days = 7);

public sealed record TenantAlertRuleDto(
    Guid Id,
    Guid TenantId,
    string RuleType,
    string DisplayName,
    string Description,
    bool IsEnabled,
    decimal ThresholdValue,
    string ThresholdUnit,
    string ConfigJson,
    IReadOnlyList<string> VisibleRoles,
    DateTimeOffset UpdatedAt);

public sealed record UpdateAlertRuleRequest(
    bool IsEnabled,
    decimal ThresholdValue,
    string? ConfigJson = null);

public sealed record AnomalyScanRunResult(
    Guid TenantId,
    int ScannersExecuted,
    int AnomaliesCreated,
    int ProposalsDrafted,
    int SkippedDuplicates);

public sealed record DashboardSummaryDto(
    Guid TenantId,
    string Role,
    string CurrencyCode,
    decimal? Revenue30d,
    int? OrdersCount30d,
    int? LowStockCount,
    int? DeadStockCount,
    int? OverdueInvoicesCount,
    decimal? OverdueAmount,
    int? ExpiringContractsCount,
    int OpenAnomaliesCount,
    int PendingApprovalsCount,
    IReadOnlyList<ActiveAnomalySummary> TopAnomalies);

public sealed record PolishDraftRequest(
    string? Subject = null,
    string? Body = null,
    string? Tone = null);

public sealed record PolishDraftResponse(
    Guid ProposalId,
    string Subject,
    string Body,
    string ModelName,
    bool UsedFallback);

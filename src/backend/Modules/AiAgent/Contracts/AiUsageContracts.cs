namespace SmeAssistant.Modules.AiAgent.Contracts;

public sealed record AiUsageOperationBreakdownDto(
    string OperationType,
    int RequestCount,
    long PromptTokens,
    long CompletionTokens,
    long EmbeddingTokens,
    long TotalTokens,
    decimal EstimatedCostUsd);

public sealed record WorkspaceAiUsageSummaryDto(
    Guid TenantId,
    string UsageMonth,
    long MonthlyTokenQuota,
    long UsedTokens,
    double UsagePercent,
    decimal EstimatedCostUsd,
    bool IsQuotaExhausted,
    IReadOnlyList<AiUsageOperationBreakdownDto> BreakdownByOperation);

public sealed record PlatformTenantAiUsageDto(
    Guid TenantId,
    string TenantName,
    string TenantSlug,
    bool IsActive,
    long MonthlyTokenQuota,
    long UsedTokens,
    double UsagePercent,
    decimal EstimatedCostUsd,
    bool IsQuotaExhausted);

public sealed record PlatformAiUsageSummaryDto(
    string UsageMonth,
    long TotalUsedTokens,
    decimal TotalEstimatedCostUsd,
    IReadOnlyList<PlatformTenantAiUsageDto> Tenants);

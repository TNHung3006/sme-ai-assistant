using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.AnomalyAutomation.Abstractions;

public sealed record AnomalyScanContext(
    Guid TenantId,
    string TenantName,
    string Timezone,
    string CurrencyCode,
    string ReplyToEmail,
    DateTimeOffset UtcNow,
    DateOnly LocalToday,
    TenantAlertRule Rule);

public sealed record ScannedAnomalyCandidate(
    string RuleCode,
    string DedupKey,
    string Severity,
    string Title,
    string Description,
    IReadOnlyList<string> VisibleRoles,
    string? SuggestedActionType,
    string? EntityType,
    Guid? EntityId,
    string MetadataJson,
    CreateProposalRequest? DraftProposal);

/// <summary>
/// Deterministic zero-LLM anomaly scanner evaluated against tenant ERP data.
/// </summary>
public interface IAnomalyScanner
{
    string RuleCode { get; }

    Task<IReadOnlyList<ScannedAnomalyCandidate>> ScanAsync(
        AnomalyScanContext context,
        CancellationToken ct = default);
}

using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.AnomalyAutomation.Domain;

public static class AnomalyStatuses
{
    public const string Open = "Open";
    public const string Acknowledged = "Acknowledged";
    public const string Snoozed = "Snoozed";
    public const string Resolved = "Resolved";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Open,
        Acknowledged,
        Snoozed,
        Resolved
    };
}

public static class AnomalySeverity
{
    public const string Info = "Info";
    public const string Warning = "Warning";
    public const string Critical = "Critical";

    public static int Rank(string? severity) => severity switch
    {
        Critical => 3,
        Warning => 2,
        Info => 1,
        _ => 0
    };
}

public static class AnomalyRuleCodes
{
    public const string RevenueDrop = "REVENUE_DROP";
    public const string LowStock = "LOW_STOCK";
    public const string DeadStock = "DEAD_STOCK";
    public const string ContractExpiring = "CONTRACT_EXPIRING";
    public const string InvoiceOverdue = "INVOICE_OVERDUE";

    public static readonly IReadOnlyDictionary<string, string> CanonicalByLower =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [RevenueDrop] = RevenueDrop,
            [LowStock] = LowStock,
            [DeadStock] = DeadStock,
            [ContractExpiring] = ContractExpiring,
            [InvoiceOverdue] = InvoiceOverdue
        };
}

/// <summary>
/// Deterministic anomaly detected by a scheduled or on-demand scanner with role-based visibility and deduplication.
/// </summary>
public sealed class Anomaly : TenantScopedEntity
{
    public string RuleCode { get; set; } = string.Empty;
    public string DedupKey { get; set; } = string.Empty;
    public string Severity { get; set; } = AnomalySeverity.Warning;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Status { get; set; } = AnomalyStatuses.Open;
    public DateTimeOffset? SnoozedUntil { get; set; }
    public DateTimeOffset DetectedAt { get; set; }
    public DateTimeOffset? AcknowledgedAt { get; set; }
    public Guid? AcknowledgedByUserId { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public Guid? ResolvedByUserId { get; set; }
    public string VisibleRoles { get; set; } = string.Empty;
    public string? SuggestedActionType { get; set; }
    public Guid? SuggestedProposalId { get; set; }
    public string? EntityType { get; set; }
    public Guid? EntityId { get; set; }
    public string MetadataJson { get; set; } = "{}";
}

/// <summary>
/// Per-tenant configurable rule & threshold governing a deterministic anomaly scanner.
/// </summary>
public sealed class TenantAlertRule : TenantScopedEntity
{
    public string RuleType { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public decimal ThresholdValue { get; set; }
    public string ThresholdUnit { get; set; } = string.Empty;
    public string ConfigJson { get; set; } = "{}";
    public string VisibleRoles { get; set; } = string.Empty;
}

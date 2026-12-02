using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.AnomalyAutomation.Domain;

public static class ActionProposalStatuses
{
    public const string PendingApproval = "PendingApproval";
    public const string Approved = "Approved";
    public const string Executing = "Executing";
    public const string Executed = "Executed";
    public const string Failed = "Failed";
    public const string Rejected = "Rejected";
    public const string Expired = "Expired";
}

public static class ActionTypes
{
    public const string CreatePurchaseRequest = "CreatePurchaseRequest";
    public const string SendDebtReminderEmail = "SendDebtReminderEmail";
    public const string SendContractRenewalEmail = "SendContractRenewalEmail";
    public const string GenerateAndSendReport = "GenerateAndSendReport";

    public static readonly IReadOnlyDictionary<string, string> CanonicalByLower =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [CreatePurchaseRequest] = CreatePurchaseRequest,
            [SendDebtReminderEmail] = SendDebtReminderEmail,
            [SendContractRenewalEmail] = SendContractRenewalEmail,
            [GenerateAndSendReport] = GenerateAndSendReport
        };
}

/// <summary>
/// Human-in-the-Loop action proposal awaiting review, approval, and idempotent background execution.
/// </summary>
public sealed class ActionProposal : TenantScopedEntity
{
    public string ActionType { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = "{}";
    public string Source { get; set; } = "AiAgent";
    public Guid? SourceReferenceId { get; set; }
    public string Status { get; set; } = ActionProposalStatuses.PendingApproval;
    public DateTimeOffset ExpiresAt { get; set; }
    public Guid? RequestedByUserId { get; set; }
    public Guid? ApprovedByUserId { get; set; }
    public string? ApprovedByRole { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public Guid? RejectedByUserId { get; set; }
    public DateTimeOffset? RejectedAt { get; set; }
    public string? RejectionReason { get; set; }
    public DateTimeOffset? ExecutedAt { get; set; }
    public string ExecutionIdempotencyKey { get; set; } = string.Empty;
    public string? ExecutionResultJson { get; set; }
    public string? FailureReason { get; set; }
    public string? HangfireJobId { get; set; }
    public int RetryCount { get; set; }
    public long Version { get; set; } = 1;
}

public static class ExecutionReceiptStatuses
{
    public const string Claimed = "Claimed";
    public const string Succeeded = "Succeeded";
    public const string Failed = "Failed";
}

/// <summary>
/// Dedicated idempotency receipt persisted before external side effects so Hangfire retries
/// execute an approved proposal at most once.
/// </summary>
public sealed class ActionExecutionReceipt : TenantScopedEntity
{
    public Guid ProposalId { get; set; }
    public string ExecutionIdempotencyKey { get; set; } = string.Empty;
    public string ActionType { get; set; } = string.Empty;
    public string Status { get; set; } = ExecutionReceiptStatuses.Claimed;
    public string? ExternalReference { get; set; }
    public string? ResultJson { get; set; }
    public string? ErrorMessage { get; set; }
}

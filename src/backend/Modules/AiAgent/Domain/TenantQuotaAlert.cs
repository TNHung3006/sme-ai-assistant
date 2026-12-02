using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.AiAgent.Domain;

/// <summary>
/// Idempotency marker guaranteeing 80% and 100% monthly token quota alerts fire at most once per tenant per month.
/// </summary>
public sealed class TenantQuotaAlert : TenantScopedEntity
{
    public string UsageMonth { get; set; } = string.Empty;
    public int ThresholdPercent { get; set; }
    public long UsedTokensAtTrigger { get; set; }
    public long MonthlyQuotaAtTrigger { get; set; }
    public DateTimeOffset NotifiedAt { get; set; }
}

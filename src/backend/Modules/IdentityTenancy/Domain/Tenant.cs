namespace SmeAssistant.Modules.IdentityTenancy.Domain;

/// <summary>
/// Represents an SME tenant workspace provisioned by a PlatformAdmin.
/// </summary>
public sealed class Tenant
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string Plan { get; set; } = "Starter";
    public string Timezone { get; set; } = "Asia/Ho_Chi_Minh";
    public string CurrencyCode { get; set; } = "VND";
    public string ReplyToEmail { get; set; } = string.Empty;
    public long MonthlyTokenQuota { get; set; } = 1_000_000;
    public string SettingsJson { get; set; } = "{\"warehouse_pr_max_qty_limit\":50}";
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

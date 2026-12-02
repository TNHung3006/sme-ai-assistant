using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Domain;

public sealed class Customer : TenantScopedEntity
{
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? ShippingAddress { get; set; }
    public string? Segment { get; set; }
    public string? ExternalRefId { get; set; }
}

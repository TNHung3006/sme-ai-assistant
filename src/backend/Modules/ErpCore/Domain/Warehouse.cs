using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Domain;

public sealed class Warehouse : TenantScopedEntity
{
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Address { get; set; }
    public bool IsDefault { get; set; }
}

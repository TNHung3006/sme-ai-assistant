using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Domain;

public sealed class InventoryBalance : TenantScopedEntity
{
    public Guid WarehouseId { get; set; }
    public Guid ProductId { get; set; }
    public decimal QtyOnHand { get; set; }
    public decimal QtyReserved { get; set; }
    public long Version { get; set; } = 1;

    public decimal QtyAvailable => QtyOnHand - QtyReserved;

    public Warehouse? Warehouse { get; set; }
    public Product? Product { get; set; }
}

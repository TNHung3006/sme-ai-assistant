using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Domain;

public static class InventoryTxnTypes
{
    public const string In = "IN";
    public const string Out = "OUT";
    public const string Adjust = "ADJUST";
}

public static class InventoryRefTypes
{
    public const string SalesOrder = "SalesOrder";
    public const string GoodsReceipt = "GoodsReceipt";
    public const string ManualAdjust = "ManualAdjust";
    public const string ExternalSync = "ExternalSync";
}

public sealed class InventoryTransaction : TenantScopedEntity
{
    public Guid WarehouseId { get; set; }
    public Guid ProductId { get; set; }
    public string TxnType { get; set; } = InventoryTxnTypes.Adjust;
    public decimal QtyDelta { get; set; }
    public decimal? UnitCost { get; set; }
    public string RefType { get; set; } = InventoryRefTypes.ManualAdjust;
    public Guid? RefId { get; set; }
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;
    public Guid? CreatedBy { get; set; }

    public Warehouse? Warehouse { get; set; }
    public Product? Product { get; set; }
}

using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Domain;

public sealed class GoodsReceiptItem : TenantScopedEntity
{
    public Guid GoodsReceiptId { get; set; }
    public Guid ProductId { get; set; }
    public decimal QtyReceived { get; set; }
    public decimal UnitCost { get; set; }

    public GoodsReceipt? GoodsReceipt { get; set; }
    public Product? Product { get; set; }
}

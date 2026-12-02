using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Domain;

public sealed class GoodsReceipt : TenantScopedEntity
{
    public string ReceiptNo { get; set; } = string.Empty;
    public Guid PurchaseRequestId { get; set; }
    public Guid WarehouseId { get; set; }
    public Guid? SupplierId { get; set; }
    public DateTimeOffset ReceivedAt { get; set; } = DateTimeOffset.UtcNow;
    public Guid? ReceivedBy { get; set; }
    public string? Notes { get; set; }

    public PurchaseRequest? PurchaseRequest { get; set; }
    public Warehouse? Warehouse { get; set; }
    public Supplier? Supplier { get; set; }
    public List<GoodsReceiptItem> Items { get; set; } = [];
}

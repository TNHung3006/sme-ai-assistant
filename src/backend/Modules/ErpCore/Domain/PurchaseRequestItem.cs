using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Domain;

public sealed class PurchaseRequestItem : TenantScopedEntity
{
    public Guid PurchaseRequestId { get; set; }
    public Guid ProductId { get; set; }
    public decimal QtyRequested { get; set; }
    public decimal QtyReceived { get; set; }
    public decimal UnitCost { get; set; }
    public decimal LineTotal { get; set; }

    public PurchaseRequest? PurchaseRequest { get; set; }
    public Product? Product { get; set; }
}

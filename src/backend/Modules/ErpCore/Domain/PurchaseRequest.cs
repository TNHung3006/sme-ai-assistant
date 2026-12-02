using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Domain;

public static class PurchaseRequestStatuses
{
    public const string Draft = "Draft";
    public const string Approved = "Approved";
    public const string Ordered = "Ordered";
    public const string PartiallyReceived = "PartiallyReceived";
    public const string Received = "Received";
    public const string Cancelled = "Cancelled";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Draft,
        Approved,
        Ordered,
        PartiallyReceived,
        Received,
        Cancelled
    };
}

public static class PurchaseRequestSources
{
    public const string Manual = "Manual";
    public const string AiProposal = "AiProposal";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Manual,
        AiProposal
    };
}

public sealed class PurchaseRequest : TenantScopedEntity
{
    public string RequestNo { get; set; } = string.Empty;
    public Guid? SupplierId { get; set; }
    public Guid WarehouseId { get; set; }
    public string Status { get; set; } = PurchaseRequestStatuses.Draft;
    public string Source { get; set; } = PurchaseRequestSources.Manual;
    public decimal TotalQty { get; set; }
    public decimal EstimatedAmount { get; set; }
    public string? Reason { get; set; }
    public Guid? CreatedBy { get; set; }
    public Guid? ApprovedBy { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public long Version { get; set; } = 1;

    public Supplier? Supplier { get; set; }
    public Warehouse? Warehouse { get; set; }
    public List<PurchaseRequestItem> Items { get; set; } = [];
}

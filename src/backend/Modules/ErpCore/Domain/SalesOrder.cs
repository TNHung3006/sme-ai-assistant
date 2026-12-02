using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Domain;

public static class OrderOrigins
{
    public const string BuiltInErp = "BuiltInErp";
    public const string ExternalSync = "ExternalSync";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        BuiltInErp,
        ExternalSync
    };
}

public static class SalesOrderStatuses
{
    public const string Draft = "Draft";
    public const string Confirmed = "Confirmed";
    public const string Completed = "Completed";
    public const string Cancelled = "Cancelled";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Draft,
        Confirmed,
        Completed,
        Cancelled
    };
}

public sealed class SalesOrder : TenantScopedEntity
{
    public string OrderNo { get; set; } = string.Empty;
    public Guid CustomerId { get; set; }
    public Guid? SalesRepId { get; set; }
    public Guid WarehouseId { get; set; }
    public DateOnly OrderDate { get; set; }
    public string Origin { get; set; } = OrderOrigins.BuiltInErp;
    public string Status { get; set; } = SalesOrderStatuses.Draft;
    public decimal Subtotal { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal TotalAmount { get; set; }
    public decimal TotalCost { get; set; }
    public string? ExternalRefId { get; set; }
    public long Version { get; set; } = 1;

    public Customer? Customer { get; set; }
    public Warehouse? Warehouse { get; set; }
    public List<SalesOrderItem> Items { get; set; } = [];
}

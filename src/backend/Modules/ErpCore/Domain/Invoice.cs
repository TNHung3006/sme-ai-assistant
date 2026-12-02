using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Domain;

public static class InvoiceStatuses
{
    public const string Unpaid = "Unpaid";
    public const string PartiallyPaid = "PartiallyPaid";
    public const string Paid = "Paid";
    public const string Overdue = "Overdue";
    public const string Cancelled = "Cancelled";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Unpaid,
        PartiallyPaid,
        Paid,
        Overdue,
        Cancelled
    };
}

public sealed class Invoice : TenantScopedEntity
{
    public string InvoiceNo { get; set; } = string.Empty;
    public Guid? SalesOrderId { get; set; }
    public Guid CustomerId { get; set; }
    public DateOnly IssueDate { get; set; }
    public DateOnly DueDate { get; set; }
    public decimal TotalAmount { get; set; }
    public decimal PaidAmount { get; set; }
    public string Status { get; set; } = InvoiceStatuses.Unpaid;
    public string Origin { get; set; } = OrderOrigins.BuiltInErp;
    public string? ExternalRefId { get; set; }
    public long Version { get; set; } = 1;

    public SalesOrder? SalesOrder { get; set; }
    public Customer? Customer { get; set; }
}

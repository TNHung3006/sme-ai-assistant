using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Domain;

public static class ImportEntityTypes
{
    public const string Products = "Products";
    public const string Inventory = "Inventory";
    public const string Orders = "Orders";
    public const string Invoices = "Invoices";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Products,
        Inventory,
        Orders,
        Invoices
    };

    public static bool TryNormalize(string? raw, out string normalized)
    {
        if (!string.IsNullOrWhiteSpace(raw))
        {
            foreach (var candidate in All)
            {
                if (string.Equals(candidate, raw.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    normalized = candidate;
                    return true;
                }
            }
        }

        normalized = string.Empty;
        return false;
    }
}

public static class ImportJobStatuses
{
    public const string Previewed = "Previewed";
    public const string Processing = "Processing";
    public const string Completed = "Completed";
    public const string Failed = "Failed";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Previewed,
        Processing,
        Completed,
        Failed
    };
}

public sealed class ImportJob : TenantScopedEntity
{
    public string EntityType { get; set; } = ImportEntityTypes.Products;
    public string FileName { get; set; } = string.Empty;
    public string FileStorageKey { get; set; } = string.Empty;
    public string Status { get; set; } = ImportJobStatuses.Previewed;
    public string? ColumnMappingJson { get; set; }
    public int TotalRows { get; set; }
    public int InsertedRows { get; set; }
    public int UpdatedRows { get; set; }
    public int FailedRows { get; set; }
    public string? ErrorReportJson { get; set; }
    public Guid? CreatedBy { get; set; }
    public string? CreatedByRole { get; set; }
    public long Version { get; set; } = 1;
}

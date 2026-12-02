using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.DocumentRag.Domain;

public static class DocumentTypes
{
    public const string Contract = "Contract";
    public const string Invoice = "Invoice";
    public const string Sop = "Sop";
    public const string Policy = "Policy";
    public const string Other = "Other";

    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        [Contract] = Contract,
        [Invoice] = Invoice,
        [Sop] = Sop,
        [Policy] = Policy,
        [Other] = Other
    };

    public static bool TryNormalize(string? raw, out string normalized)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            normalized = string.Empty;
            return false;
        }

        return Map.TryGetValue(raw.Trim(), out normalized!);
    }
}

public static class DocumentAccessLevels
{
    public const string PublicInternal = "PublicInternal";
    public const string Sales = "Sales";
    public const string Warehouse = "Warehouse";
    public const string Finance = "Finance";
    public const string ExecutiveConfidential = "ExecutiveConfidential";

    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        [PublicInternal] = PublicInternal,
        [Sales] = Sales,
        [Warehouse] = Warehouse,
        [Finance] = Finance,
        [ExecutiveConfidential] = ExecutiveConfidential
    };

    private static readonly IReadOnlyList<string> OwnerLevels =
        [PublicInternal, Sales, Warehouse, Finance, ExecutiveConfidential];

    private static readonly IReadOnlyList<string> AccountantLevels =
        [PublicInternal, Finance];

    private static readonly IReadOnlyList<string> WarehouseLevels =
        [PublicInternal, Warehouse];

    private static readonly IReadOnlyList<string> SalesLevels =
        [PublicInternal, Sales];

    public static bool TryNormalize(string? raw, out string normalized)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            normalized = string.Empty;
            return false;
        }

        return Map.TryGetValue(raw.Trim(), out normalized!);
    }

    public static IReadOnlyList<string> GetAllowedLevelsForRole(string? workspaceRole)
        => workspaceRole switch
        {
            WorkspaceRoles.Owner => OwnerLevels,
            WorkspaceRoles.Accountant => AccountantLevels,
            WorkspaceRoles.WarehouseManager => WarehouseLevels,
            WorkspaceRoles.SalesStaff => SalesLevels,
            _ => Array.Empty<string>()
        };

    public static bool CanRoleAccess(string? workspaceRole, string accessLevel)
        => GetAllowedLevelsForRole(workspaceRole).Contains(accessLevel, StringComparer.Ordinal);
}

public static class DocumentStatuses
{
    public const string Pending = "Pending";
    public const string Indexing = "Indexing";
    public const string Ready = "Ready";
    public const string PausedQuota = "PausedQuota";
    public const string Failed = "Failed";
}

public static class DocumentUploadLimits
{
    public const long MaxFileSizeBytes = 25L * 1024L * 1024L;
    public const string PdfMimeType = "application/pdf";
    public const string DocxMimeType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    public static bool TryResolveAllowedMimeType(string? fileName, string? contentType, out string normalizedMimeType)
    {
        var ext = Path.GetExtension(fileName ?? string.Empty)?.ToLowerInvariant();
        var mime = contentType?.Split(';', 2)[0].Trim().ToLowerInvariant();

        if (ext == ".pdf" && (string.IsNullOrEmpty(mime) || mime == PdfMimeType || mime == "application/x-pdf"))
        {
            normalizedMimeType = PdfMimeType;
            return true;
        }

        if (ext == ".docx" && (string.IsNullOrEmpty(mime) || mime == DocxMimeType))
        {
            normalizedMimeType = DocxMimeType;
            return true;
        }

        normalizedMimeType = string.Empty;
        return false;
    }
}

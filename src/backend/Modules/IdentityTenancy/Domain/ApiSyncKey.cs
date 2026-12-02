using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.IdentityTenancy.Domain;

/// <summary>
/// Canonical permission scopes assignable to external integration API sync keys.
/// </summary>
public static class ApiSyncScopes
{
    public const string Products = "sync:products";
    public const string Inventory = "sync:inventory";
    public const string Orders = "sync:orders";
    public const string Invoices = "sync:invoices";

    public static readonly IReadOnlyList<string> OrderedAll =
    [
        Products,
        Inventory,
        Orders,
        Invoices
    ];

    public static readonly IReadOnlySet<string> All = new HashSet<string>(OrderedAll, StringComparer.Ordinal);
}

/// <summary>
/// Tenant-scoped scoped API key credential for external POS/ERP synchronization.
/// Stores only a SHA-256 hash and display prefix; plaintext is never persisted.
/// </summary>
public sealed class ApiSyncKey : TenantScopedEntity
{
    public string Name { get; set; } = string.Empty;
    public string KeyPrefix { get; set; } = string.Empty;
    public string KeyHash { get; set; } = string.Empty;
    public string Scopes { get; set; } = string.Empty;
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public Guid? CreatedBy { get; set; }

    public Tenant? Tenant { get; set; }
}

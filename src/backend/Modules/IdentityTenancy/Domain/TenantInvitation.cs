using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.IdentityTenancy.Domain;

/// <summary>
/// Tenant-scoped 72-hour workspace invitation storing only the SHA-256 hash of the invite token.
/// </summary>
public sealed class TenantInvitation : TenantScopedEntity
{
    public string Email { get; set; } = string.Empty;
    public string Role { get; set; } = WorkspaceRoles.SalesStaff;
    public string TokenHash { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? AcceptedAt { get; set; }
    public Guid? InvitedBy { get; set; }

    public Tenant? Tenant { get; set; }
}

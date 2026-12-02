using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.IdentityTenancy.Domain;

public static class MembershipStatus
{
    public const string Active = "Active";
    public const string Revoked = "Revoked";
}

/// <summary>
/// Tenant-scoped membership linking a user to a workspace with one of the 4 SME roles.
/// </summary>
public sealed class TenantMembership : TenantScopedEntity
{
    public Guid UserId { get; set; }
    public string Role { get; set; } = WorkspaceRoles.SalesStaff;
    public string Status { get; set; } = MembershipStatus.Active;

    public Tenant? Tenant { get; set; }
    public User? User { get; set; }
}

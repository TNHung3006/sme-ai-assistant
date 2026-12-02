namespace SmeAssistant.SharedKernel.Tenancy;

public interface ITenantContext
{
    Guid? TenantId { get; }
    Guid? UserId { get; }
    string? WorkspaceRole { get; }
    bool IsPlatformAdmin { get; }
}

public sealed class MutableTenantContext : ITenantContext
{
    public Guid? TenantId { get; private set; }
    public Guid? UserId { get; private set; }
    public string? WorkspaceRole { get; private set; }
    public bool IsPlatformAdmin { get; private set; }

    public void SetContext(
        Guid? tenantId,
        Guid? userId,
        string? workspaceRole,
        bool isPlatformAdmin = false)
    {
        TenantId = tenantId;
        UserId = userId;
        WorkspaceRole = workspaceRole;
        IsPlatformAdmin = isPlatformAdmin;
    }

    public void Clear()
    {
        TenantId = null;
        UserId = null;
        WorkspaceRole = null;
        IsPlatformAdmin = false;
    }
}

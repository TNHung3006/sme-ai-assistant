using SmeAssistant.Modules.IdentityTenancy.Domain;

namespace SmeAssistant.Modules.IdentityTenancy.Services;

public sealed record TenantProvisionedContext(Tenant Tenant, Guid? ProvisionedByUserId);

/// <summary>
/// Hook invoked when a new workspace tenant is provisioned so downstream modules can seed default metadata.
/// </summary>
public interface ITenantProvisioningHook
{
    Task OnTenantProvisionedAsync(TenantProvisionedContext context, CancellationToken ct = default);
}

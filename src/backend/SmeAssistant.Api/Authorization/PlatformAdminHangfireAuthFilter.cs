using Hangfire.Dashboard;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Api.Authorization;

/// <summary>
/// Restricts Hangfire Dashboard access strictly to authenticated PlatformAdmin users.
/// </summary>
public sealed class PlatformAdminHangfireAuthFilter : IDashboardAuthorizationFilter
{
    public bool Authorize(DashboardContext context)
    {
        var httpContext = context.GetHttpContext();
        if (httpContext.User.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        var tenantContext = httpContext.RequestServices.GetService<ITenantContext>();
        var sysRole = httpContext.User.FindFirst("sys_role")?.Value;

        return tenantContext is { IsPlatformAdmin: true }
            && string.Equals(sysRole, SystemRoles.PlatformAdmin, StringComparison.Ordinal);
    }
}

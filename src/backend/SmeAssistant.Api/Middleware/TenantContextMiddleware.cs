using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.IdentityTenancy.Domain;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Api.Middleware;

/// <summary>
/// Populates <see cref="ITenantContext"/> from verified JWT claims and enforces live DB checks
/// on user status, tenant status, membership status, and role equality on every request.
/// </summary>
public sealed class TenantContextMiddleware
{
    private readonly RequestDelegate _next;

    public TenantContextMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(
        HttpContext context,
        MutableTenantContext mutableTenantContext,
        IdentityDbContext db)
    {
        mutableTenantContext.Clear();

        try
        {
            if (context.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            if (context.User.Identity?.IsAuthenticated != true)
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            var subClaim = context.User.FindFirst("sub")?.Value;
            if (!Guid.TryParse(subClaim, out var userId))
            {
                await WriteRejectAsync(context, StatusCodes.Status401Unauthorized, "INVALID_TOKEN_SUB", "Missing or invalid subject claim.")
                    .ConfigureAwait(false);
                return;
            }

            var sysRoleClaim = context.User.FindFirst("sys_role")?.Value;
            var tidClaim = context.User.FindFirst("tid")?.Value;
            Guid? tenantId = null;
            if (!string.IsNullOrWhiteSpace(tidClaim))
            {
                if (!Guid.TryParse(tidClaim, out var parsedTenantId))
                {
                    await WriteRejectAsync(context, StatusCodes.Status401Unauthorized, "INVALID_TOKEN_TID", "Invalid tenant claim.")
                        .ConfigureAwait(false);
                    return;
                }

                tenantId = parsedTenantId;
            }

            var jwtRole = context.User.FindFirst("role")?.Value;

            var user = await db.Users
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == userId, context.RequestAborted)
                .ConfigureAwait(false);

            if (user is null || !user.IsActive)
            {
                await WriteRejectAsync(context, StatusCodes.Status401Unauthorized, "USER_INACTIVE", "User account is inactive or missing.")
                    .ConfigureAwait(false);
                return;
            }

            if (string.Equals(sysRoleClaim, SystemRoles.PlatformAdmin, StringComparison.Ordinal)
                && !string.Equals(user.SystemRole, SystemRoles.PlatformAdmin, StringComparison.Ordinal))
            {
                await WriteRejectAsync(context, StatusCodes.Status403Forbidden, "SYSTEM_ROLE_REVOKED", "PlatformAdmin privilege has been revoked.")
                    .ConfigureAwait(false);
                return;
            }

            var isPlatformAdmin = string.Equals(user.SystemRole, SystemRoles.PlatformAdmin, StringComparison.Ordinal)
                && string.Equals(sysRoleClaim, SystemRoles.PlatformAdmin, StringComparison.Ordinal);

            if (!tenantId.HasValue)
            {
                if (isPlatformAdmin)
                {
                    mutableTenantContext.SetContext(null, user.Id, null, isPlatformAdmin: true);
                    await _next(context).ConfigureAwait(false);
                    return;
                }

                await WriteRejectAsync(context, StatusCodes.Status401Unauthorized, "MISSING_TENANT_CLAIM", "Workspace tenant claim is required.")
                    .ConfigureAwait(false);
                return;
            }

            if (string.IsNullOrWhiteSpace(jwtRole))
            {
                await WriteRejectAsync(context, StatusCodes.Status401Unauthorized, "MISSING_ROLE_CLAIM", "Workspace role claim is required.")
                    .ConfigureAwait(false);
                return;
            }

            // Set context prior to transactional query so TenantSessionInterceptor binds app.current_tenant_id for PostgreSQL RLS.
            mutableTenantContext.SetContext(tenantId.Value, user.Id, jwtRole, isPlatformAdmin);

            var (tenant, membership) = await db.ExecuteInTransactionAsync(async ct =>
            {
                var loadedTenant = await db.Tenants
                    .AsNoTracking()
                    .FirstOrDefaultAsync(t => t.Id == tenantId.Value, ct)
                    .ConfigureAwait(false);

                var loadedMembership = await db.TenantMemberships
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .FirstOrDefaultAsync(m => m.TenantId == tenantId.Value && m.UserId == user.Id, ct)
                    .ConfigureAwait(false);

                return (loadedTenant, loadedMembership);
            }, context.RequestAborted).ConfigureAwait(false);

            if (tenant is null || !tenant.IsActive)
            {
                mutableTenantContext.Clear();
                await WriteRejectAsync(context, StatusCodes.Status403Forbidden, "TENANT_INACTIVE", "Workspace tenant is suspended or missing.")
                    .ConfigureAwait(false);
                return;
            }

            if (membership is null || !string.Equals(membership.Status, MembershipStatus.Active, StringComparison.Ordinal))
            {
                mutableTenantContext.Clear();
                await WriteRejectAsync(context, StatusCodes.Status401Unauthorized, "MEMBERSHIP_REVOKED", "Workspace membership is revoked.")
                    .ConfigureAwait(false);
                return;
            }

            if (!string.Equals(membership.Role, jwtRole, StringComparison.Ordinal))
            {
                mutableTenantContext.Clear();
                await WriteRejectAsync(context, StatusCodes.Status403Forbidden, "ROLE_MISMATCH", "Workspace role changed; please re-authenticate.")
                    .ConfigureAwait(false);
                return;
            }

            Activity.Current?.SetTag("sme.tenant_id", tenantId.Value);
            Activity.Current?.SetTag("sme.user_id", user.Id);
            Activity.Current?.SetTag("sme.role", jwtRole);

            await _next(context).ConfigureAwait(false);
        }
        finally
        {
            mutableTenantContext.Clear();
        }
    }

    private static async Task WriteRejectAsync(HttpContext context, int statusCode, string code, string message)
    {
        context.Response.StatusCode = statusCode;
        await context.Response.WriteAsJsonAsync(new { code, message }, context.RequestAborted).ConfigureAwait(false);
    }
}

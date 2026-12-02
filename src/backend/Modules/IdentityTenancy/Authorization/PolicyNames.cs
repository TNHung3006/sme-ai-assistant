using Microsoft.Extensions.DependencyInjection;
using SmeAssistant.Modules.IdentityTenancy.Domain;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.IdentityTenancy.Authorization;

/// <summary>
/// Authorization policy names shared across all backend modules.
/// </summary>
public static class PolicyNames
{
    public const string PlatformAdminOnly = "PlatformAdminOnly";
    public const string OwnerOnly = "OwnerOnly";
    public const string FinanceAccess = "FinanceAccess";
    public const string WarehouseAccess = "WarehouseAccess";
    public const string SalesAccess = "SalesAccess";
    public const string WorkspaceMember = "WorkspaceMember";
    public const string SyncProducts = "SyncProducts";
    public const string SyncInventory = "SyncInventory";
    public const string SyncOrders = "SyncOrders";
    public const string SyncInvoices = "SyncInvoices";

    public static IServiceCollection AddIdentityTenancyPolicies(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddAuthorizationBuilder()
            .AddPolicy(PlatformAdminOnly, policy =>
                policy.RequireAuthenticatedUser()
                    .RequireClaim("sys_role", SystemRoles.PlatformAdmin))
            .AddPolicy(OwnerOnly, policy =>
                policy.RequireAuthenticatedUser()
                    .RequireClaim("tid")
                    .RequireClaim("role", WorkspaceRoles.Owner))
            .AddPolicy(FinanceAccess, policy =>
                policy.RequireAuthenticatedUser()
                    .RequireClaim("tid")
                    .RequireClaim("role", WorkspaceRoles.Owner, WorkspaceRoles.Accountant))
            .AddPolicy(WarehouseAccess, policy =>
                policy.RequireAuthenticatedUser()
                    .RequireClaim("tid")
                    .RequireClaim("role", WorkspaceRoles.Owner, WorkspaceRoles.WarehouseManager))
            .AddPolicy(SalesAccess, policy =>
                policy.RequireAuthenticatedUser()
                    .RequireClaim("tid")
                    .RequireClaim("role", WorkspaceRoles.Owner, WorkspaceRoles.SalesStaff))
            .AddPolicy(WorkspaceMember, policy =>
                policy.RequireAuthenticatedUser()
                    .RequireClaim("tid")
                    .RequireClaim("role",
                        WorkspaceRoles.Owner,
                        WorkspaceRoles.Accountant,
                        WorkspaceRoles.WarehouseManager,
                        WorkspaceRoles.SalesStaff))
            .AddPolicy(SyncProducts, policy =>
                policy.AddAuthenticationSchemes(ApiKeyAuthenticationDefaults.AuthenticationScheme)
                    .RequireAuthenticatedUser()
                    .RequireClaim("tid")
                    .RequireClaim("sync_scope", ApiSyncScopes.Products))
            .AddPolicy(SyncInventory, policy =>
                policy.AddAuthenticationSchemes(ApiKeyAuthenticationDefaults.AuthenticationScheme)
                    .RequireAuthenticatedUser()
                    .RequireClaim("tid")
                    .RequireClaim("sync_scope", ApiSyncScopes.Inventory))
            .AddPolicy(SyncOrders, policy =>
                policy.AddAuthenticationSchemes(ApiKeyAuthenticationDefaults.AuthenticationScheme)
                    .RequireAuthenticatedUser()
                    .RequireClaim("tid")
                    .RequireClaim("sync_scope", ApiSyncScopes.Orders))
            .AddPolicy(SyncInvoices, policy =>
                policy.AddAuthenticationSchemes(ApiKeyAuthenticationDefaults.AuthenticationScheme)
                    .RequireAuthenticatedUser()
                    .RequireClaim("tid")
                    .RequireClaim("sync_scope", ApiSyncScopes.Invoices));

        return services;
    }
}

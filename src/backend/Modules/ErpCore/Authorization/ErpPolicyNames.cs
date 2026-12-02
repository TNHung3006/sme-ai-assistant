using Microsoft.Extensions.DependencyInjection;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.ErpCore.Authorization;

/// <summary>
/// Authorization policy names specific to ErpCore endpoints where role combinations extend IdentityTenancy PolicyNames.
/// </summary>
public static class ErpPolicyNames
{
    public const string SupplierRead = "ErpSupplierRead";
    public const string InventoryTransactionRead = "ErpInventoryTransactionRead";
    public const string ProcurementRead = "ErpProcurementRead";
    public const string OrderComplete = "ErpOrderComplete";
    public const string ImportAccess = "ErpImportAccess";

    public static IServiceCollection AddErpCorePolicies(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        var builder = services.AddAuthorizationBuilder();
        AddWorkspaceRolePolicy(builder, SupplierRead, WorkspaceRoles.Owner, WorkspaceRoles.Accountant, WorkspaceRoles.WarehouseManager);
        AddWorkspaceRolePolicy(builder, InventoryTransactionRead, WorkspaceRoles.Owner, WorkspaceRoles.Accountant, WorkspaceRoles.WarehouseManager);
        AddWorkspaceRolePolicy(builder, ProcurementRead, WorkspaceRoles.Owner, WorkspaceRoles.Accountant, WorkspaceRoles.WarehouseManager);
        AddWorkspaceRolePolicy(builder, OrderComplete, WorkspaceRoles.Owner, WorkspaceRoles.WarehouseManager, WorkspaceRoles.SalesStaff);
        AddWorkspaceRolePolicy(builder, ImportAccess, WorkspaceRoles.Owner, WorkspaceRoles.Accountant, WorkspaceRoles.WarehouseManager);

        return services;
    }

    private static void AddWorkspaceRolePolicy(
        Microsoft.AspNetCore.Authorization.AuthorizationBuilder builder,
        string policyName,
        params string[] allowedRoles)
    {
        builder.AddPolicy(policyName, policy =>
            policy.RequireAuthenticatedUser()
                .RequireClaim("tid")
                .RequireClaim("role", allowedRoles));
    }
}

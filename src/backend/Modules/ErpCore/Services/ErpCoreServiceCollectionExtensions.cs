using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmeAssistant.Modules.ErpCore.Authorization;
using SmeAssistant.Modules.IdentityTenancy.Services;

namespace SmeAssistant.Modules.ErpCore.Services;

public static class ErpCoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers ErpCore authorization policies, catalog/contract services, and tenant provisioning hooks.
    /// The host application registers <see cref="Persistence.ErpDbContext"/> with its configured EF Core provider.
    /// </summary>
    public static IServiceCollection AddErpCoreModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.AddErpCorePolicies();

        services.AddScoped<ICatalogService, CatalogService>();
        services.AddScoped<IContractService, ContractService>();
        services.AddScoped<ISalesOrderService, SalesOrderService>();
        services.AddScoped<IInvoiceService, InvoiceService>();
        services.AddScoped<IProcurementService, ProcurementService>();
        services.AddScoped<ITenantProvisioningHook, DefaultWarehouseProvisioningHook>();

        return services;
    }
}

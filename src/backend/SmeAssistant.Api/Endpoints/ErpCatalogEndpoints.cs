using SmeAssistant.Modules.ErpCore.Authorization;
using SmeAssistant.Modules.ErpCore.Contracts;
using SmeAssistant.Modules.ErpCore.Services;
using SmeAssistant.Modules.IdentityTenancy.Authorization;

namespace SmeAssistant.Api.Endpoints;

public static class ErpCatalogEndpoints
{
    public static IEndpointRouteBuilder MapErpCatalogEndpoints(this IEndpointRouteBuilder app)
    {
        var erp = app.MapGroup("/api/v1/erp");

        MapProductEndpoints(erp.MapGroup("/products"));
        MapWarehouseEndpoints(erp.MapGroup("/warehouses"));
        MapInventoryEndpoints(erp.MapGroup("/inventory"));
        MapCustomerEndpoints(erp.MapGroup("/customers"));
        MapSupplierEndpoints(erp.MapGroup("/suppliers"));
        MapContractEndpoints(erp.MapGroup("/contracts"));

        return app;
    }

    private static void MapProductEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/", async (ICatalogService catalog, CancellationToken ct) =>
        {
            var items = await catalog.ListProductsAsync(ct).ConfigureAwait(false);
            return Results.Ok(ToObjectList(items));
        }).RequireAuthorization(PolicyNames.WorkspaceMember);

        group.MapGet("/{id:guid}", async (Guid id, ICatalogService catalog, CancellationToken ct) =>
            (await catalog.GetProductByIdAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.WorkspaceMember);

        group.MapPost("/", async (CreateProductRequest request, ICatalogService catalog, CancellationToken ct) =>
            (await catalog.CreateProductAsync(request, ct).ConfigureAwait(false))
                .ToCreatedOrProblem(dto => $"/api/v1/erp/products/{dto.Id}"))
            .RequireAuthorization(PolicyNames.WarehouseAccess);

        group.MapPut("/{id:guid}", async (Guid id, UpdateProductRequest request, ICatalogService catalog, CancellationToken ct) =>
            (await catalog.UpdateProductAsync(id, request, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.WarehouseAccess);

        group.MapDelete("/{id:guid}", async (Guid id, ICatalogService catalog, CancellationToken ct) =>
            (await catalog.DeleteProductAsync(id, ct).ConfigureAwait(false)).ToNoContentOrProblem())
            .RequireAuthorization(PolicyNames.OwnerOnly);
    }

    private static void MapWarehouseEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/", async (ICatalogService catalog, CancellationToken ct) =>
            Results.Ok(await catalog.ListWarehousesAsync(ct).ConfigureAwait(false)))
            .RequireAuthorization(PolicyNames.WorkspaceMember);

        group.MapGet("/{id:guid}", async (Guid id, ICatalogService catalog, CancellationToken ct) =>
            (await catalog.GetWarehouseByIdAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.WorkspaceMember);

        group.MapPost("/", async (CreateWarehouseRequest request, ICatalogService catalog, CancellationToken ct) =>
            (await catalog.CreateWarehouseAsync(request, ct).ConfigureAwait(false))
                .ToCreatedOrProblem(dto => $"/api/v1/erp/warehouses/{dto.Id}"))
            .RequireAuthorization(PolicyNames.WarehouseAccess);

        group.MapPut("/{id:guid}", async (Guid id, UpdateWarehouseRequest request, ICatalogService catalog, CancellationToken ct) =>
            (await catalog.UpdateWarehouseAsync(id, request, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.WarehouseAccess);

        group.MapDelete("/{id:guid}", async (Guid id, ICatalogService catalog, CancellationToken ct) =>
            (await catalog.DeleteWarehouseAsync(id, ct).ConfigureAwait(false)).ToNoContentOrProblem())
            .RequireAuthorization(PolicyNames.OwnerOnly);
    }

    private static void MapInventoryEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/", async (Guid? warehouseId, Guid? productId, ICatalogService catalog, CancellationToken ct) =>
        {
            var items = await catalog.ListInventoryAsync(warehouseId, productId, ct).ConfigureAwait(false);
            return Results.Ok(ToObjectList(items));
        }).RequireAuthorization(PolicyNames.WorkspaceMember);

        group.MapGet("/transactions", async (Guid? warehouseId, Guid? productId, ICatalogService catalog, CancellationToken ct) =>
        {
            var result = await catalog.ListInventoryTransactionsAsync(warehouseId, productId, ct).ConfigureAwait(false);
            return result.IsFailure || result.Value is null
                ? result.ToHttpProblem()
                : Results.Ok(ToObjectList(result.Value));
        }).RequireAuthorization(ErpPolicyNames.InventoryTransactionRead);

        group.MapPost("/adjustments", async (AdjustInventoryRequest request, ICatalogService catalog, CancellationToken ct) =>
            (await catalog.AdjustInventoryAsync(request, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.WarehouseAccess);
    }

    private static void MapCustomerEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/", async (ICatalogService catalog, CancellationToken ct) =>
        {
            var items = await catalog.ListCustomersAsync(ct).ConfigureAwait(false);
            return Results.Ok(ToObjectList(items));
        }).RequireAuthorization(PolicyNames.WorkspaceMember);

        group.MapGet("/{id:guid}", async (Guid id, ICatalogService catalog, CancellationToken ct) =>
            (await catalog.GetCustomerByIdAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.WorkspaceMember);

        group.MapPost("/", async (CreateCustomerRequest request, ICatalogService catalog, CancellationToken ct) =>
            (await catalog.CreateCustomerAsync(request, ct).ConfigureAwait(false))
                .ToCreatedOrProblem(dto => $"/api/v1/erp/customers/{dto.Id}"))
            .RequireAuthorization(PolicyNames.SalesAccess);

        group.MapPut("/{id:guid}", async (Guid id, UpdateCustomerRequest request, ICatalogService catalog, CancellationToken ct) =>
            (await catalog.UpdateCustomerAsync(id, request, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.OwnerOnly);

        group.MapDelete("/{id:guid}", async (Guid id, ICatalogService catalog, CancellationToken ct) =>
            (await catalog.DeleteCustomerAsync(id, ct).ConfigureAwait(false)).ToNoContentOrProblem())
            .RequireAuthorization(PolicyNames.OwnerOnly);
    }

    private static void MapSupplierEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/", async (ICatalogService catalog, CancellationToken ct) =>
            (await catalog.ListSuppliersAsync(ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(ErpPolicyNames.SupplierRead);

        group.MapGet("/{id:guid}", async (Guid id, ICatalogService catalog, CancellationToken ct) =>
            (await catalog.GetSupplierByIdAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(ErpPolicyNames.SupplierRead);

        group.MapPost("/", async (CreateSupplierRequest request, ICatalogService catalog, CancellationToken ct) =>
            (await catalog.CreateSupplierAsync(request, ct).ConfigureAwait(false))
                .ToCreatedOrProblem(dto => $"/api/v1/erp/suppliers/{dto.Id}"))
            .RequireAuthorization(PolicyNames.WarehouseAccess);

        group.MapPut("/{id:guid}", async (Guid id, UpdateSupplierRequest request, ICatalogService catalog, CancellationToken ct) =>
            (await catalog.UpdateSupplierAsync(id, request, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.WarehouseAccess);

        group.MapDelete("/{id:guid}", async (Guid id, ICatalogService catalog, CancellationToken ct) =>
            (await catalog.DeleteSupplierAsync(id, ct).ConfigureAwait(false)).ToNoContentOrProblem())
            .RequireAuthorization(PolicyNames.WarehouseAccess);
    }

    private static void MapContractEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/", async (IContractService contracts, CancellationToken ct) =>
            (await contracts.ListContractsAsync(ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.FinanceAccess);

        group.MapGet("/{id:guid}", async (Guid id, IContractService contracts, CancellationToken ct) =>
            (await contracts.GetContractByIdAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.FinanceAccess);

        group.MapPost("/", async (CreateContractRequest request, IContractService contracts, CancellationToken ct) =>
            (await contracts.CreateContractAsync(request, ct).ConfigureAwait(false))
                .ToCreatedOrProblem(dto => $"/api/v1/erp/contracts/{dto.Id}"))
            .RequireAuthorization(PolicyNames.FinanceAccess);

        group.MapPut("/{id:guid}", async (Guid id, UpdateContractRequest request, IContractService contracts, CancellationToken ct) =>
            (await contracts.UpdateContractAsync(id, request, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.FinanceAccess);

        group.MapDelete("/{id:guid}", async (Guid id, IContractService contracts, CancellationToken ct) =>
            (await contracts.DeleteContractAsync(id, ct).ConfigureAwait(false)).ToNoContentOrProblem())
            .RequireAuthorization(PolicyNames.FinanceAccess);
    }

    private static List<object> ToObjectList<T>(IEnumerable<T> items)
        => items.Select(item => (object)item!).ToList();
}

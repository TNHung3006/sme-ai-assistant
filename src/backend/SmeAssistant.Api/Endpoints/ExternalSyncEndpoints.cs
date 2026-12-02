using SmeAssistant.Modules.ErpCore.Contracts;
using SmeAssistant.Modules.ErpCore.Services;
using SmeAssistant.Modules.IdentityTenancy.Authorization;

namespace SmeAssistant.Api.Endpoints;

public static class ExternalSyncEndpoints
{
    public static IEndpointRouteBuilder MapExternalSyncEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/sync");

        group.MapPost("/products", async (
            SyncProductsRequest request,
            IExternalSyncService syncService,
            CancellationToken ct) =>
            (await syncService.SyncProductsAsync(request, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.SyncProducts);

        group.MapPost("/inventory", async (
            SyncInventoryRequest request,
            IExternalSyncService syncService,
            CancellationToken ct) =>
            (await syncService.SyncInventoryAsync(request, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.SyncInventory);

        group.MapPost("/orders", async (
            SyncOrdersRequest request,
            IExternalSyncService syncService,
            CancellationToken ct) =>
            (await syncService.SyncOrdersAsync(request, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.SyncOrders);

        group.MapPost("/invoices", async (
            SyncInvoicesRequest request,
            IExternalSyncService syncService,
            CancellationToken ct) =>
            (await syncService.SyncInvoicesAsync(request, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.SyncInvoices);

        return app;
    }
}

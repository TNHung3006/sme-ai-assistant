using SmeAssistant.Modules.ErpCore.Authorization;
using SmeAssistant.Modules.ErpCore.Contracts;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Services;
using SmeAssistant.Modules.IdentityTenancy.Authorization;

namespace SmeAssistant.Api.Endpoints;

public static class ErpTransactionEndpoints
{
    public static IEndpointRouteBuilder MapErpTransactionEndpoints(this IEndpointRouteBuilder app)
    {
        var erp = app.MapGroup("/api/v1/erp");

        MapOrderEndpoints(erp.MapGroup("/orders"));
        MapInvoiceEndpoints(erp.MapGroup("/invoices"));
        MapPurchaseRequestEndpoints(erp.MapGroup("/purchase-requests"));
        MapGoodsReceiptEndpoints(erp.MapGroup("/goods-receipts"));

        return app;
    }

    private static void MapOrderEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/", async (ISalesOrderService orders, CancellationToken ct) =>
            (await orders.ListOrdersAsync(ct).ConfigureAwait(false)).ToOkObjectListOrProblem())
            .RequireAuthorization(PolicyNames.WorkspaceMember);

        group.MapGet("/{id:guid}", async (Guid id, ISalesOrderService orders, CancellationToken ct) =>
            (await orders.GetOrderAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.WorkspaceMember);

        group.MapPost("/", async (CreateSalesOrderRequest request, ISalesOrderService orders, CancellationToken ct) =>
            (await orders.CreateDraftAsync(request, ct).ConfigureAwait(false))
                .ToCreatedOrProblem(dto => $"/api/v1/erp/orders/{dto.Id}"))
            .RequireAuthorization(PolicyNames.SalesAccess);

        group.MapPost("/{id:guid}/confirm", async (Guid id, ISalesOrderService orders, CancellationToken ct) =>
            (await orders.ConfirmOrderAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.SalesAccess);

        group.MapPost("/{id:guid}/complete", async (Guid id, ISalesOrderService orders, CancellationToken ct) =>
            (await orders.CompleteOrderAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(ErpPolicyNames.OrderComplete);

        group.MapPost("/{id:guid}/cancel", async (Guid id, ISalesOrderService orders, CancellationToken ct) =>
            (await orders.CancelOrderAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.SalesAccess);
    }

    private static void MapInvoiceEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/", async (IInvoiceService invoices, CancellationToken ct) =>
            (await invoices.ListInvoicesAsync(ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.FinanceAccess);

        group.MapGet("/{id:guid}", async (Guid id, IInvoiceService invoices, CancellationToken ct) =>
            (await invoices.GetInvoiceAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.FinanceAccess);

        group.MapPost("/{id:guid}/payments", async (
            Guid id,
            RecordInvoicePaymentRequest request,
            IInvoiceService invoices,
            CancellationToken ct) =>
            (await invoices.RecordPaymentAsync(id, request, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.FinanceAccess);
    }

    private static void MapPurchaseRequestEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/", async (IProcurementService procurement, CancellationToken ct) =>
            (await procurement.ListPurchaseRequestsAsync(ct).ConfigureAwait(false)).ToOkObjectListOrProblem())
            .RequireAuthorization(ErpPolicyNames.ProcurementRead);

        group.MapGet("/{id:guid}", async (Guid id, IProcurementService procurement, CancellationToken ct) =>
            (await procurement.GetPurchaseRequestAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(ErpPolicyNames.ProcurementRead);

        group.MapPost("/", async (CreatePurchaseRequestHttpRequest request, IProcurementService procurement, CancellationToken ct) =>
        {
            var command = new CreatePurchaseRequestCommand(
                request.WarehouseId,
                request.SupplierId,
                request.Items,
                RequestNo: request.RequestNo,
                Source: PurchaseRequestSources.Manual,
                Reason: request.Reason,
                AutoApprove: false);

            return (await procurement.CreatePurchaseRequestAsync(command, ct).ConfigureAwait(false))
                .ToCreatedOrProblem(dto => $"/api/v1/erp/purchase-requests/{dto.Id}");
        })
            .RequireAuthorization(PolicyNames.WarehouseAccess);

        group.MapPost("/{id:guid}/approve", async (Guid id, IProcurementService procurement, CancellationToken ct) =>
            (await procurement.ApprovePurchaseRequestAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.WarehouseAccess);

        group.MapPost("/{id:guid}/mark-ordered", async (Guid id, IProcurementService procurement, CancellationToken ct) =>
            (await procurement.MarkOrderedAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.WarehouseAccess);

        group.MapPost("/{id:guid}/cancel", async (Guid id, IProcurementService procurement, CancellationToken ct) =>
            (await procurement.CancelPurchaseRequestAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.WarehouseAccess);
    }

    private static void MapGoodsReceiptEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/", async (IProcurementService procurement, CancellationToken ct) =>
            (await procurement.ListGoodsReceiptsAsync(ct).ConfigureAwait(false)).ToOkObjectListOrProblem())
            .RequireAuthorization(ErpPolicyNames.ProcurementRead);

        group.MapGet("/{id:guid}", async (Guid id, IProcurementService procurement, CancellationToken ct) =>
            (await procurement.GetGoodsReceiptAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(ErpPolicyNames.ProcurementRead);

        group.MapPost("/", async (CreateGoodsReceiptRequest request, IProcurementService procurement, CancellationToken ct) =>
            (await procurement.CreateGoodsReceiptAsync(request, ct).ConfigureAwait(false))
                .ToCreatedOrProblem(dto => $"/api/v1/erp/goods-receipts/{dto.Id}"))
            .RequireAuthorization(PolicyNames.WarehouseAccess);
    }
}

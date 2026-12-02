using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.AnomalyAutomation.Abstractions;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.Modules.AnomalyAutomation.Services;
using SmeAssistant.Modules.ErpCore.Contracts;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.ErpCore.Services;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.AnomalyAutomation.Handlers;

public sealed class CreatePurchaseRequestHandler : IActionHandler
{
    private readonly IProcurementService _procurementService;
    private readonly ErpDbContext _erpDb;

    public CreatePurchaseRequestHandler(IProcurementService procurementService, ErpDbContext erpDb)
    {
        ArgumentNullException.ThrowIfNull(procurementService);
        ArgumentNullException.ThrowIfNull(erpDb);
        _procurementService = procurementService;
        _erpDb = erpDb;
    }

    public string ActionType => ActionTypes.CreatePurchaseRequest;

    public async Task<Result<ActionExecutionOutcome>> ExecuteAsync(ActionHandlerContext context, CancellationToken ct = default)
    {
        if (!ProposalPayloadHelper.TryParsePurchasePayload(
                context.PayloadJson,
                context.Summary,
                out var parsed,
                out var errCode,
                out var errMsg) || parsed is null)
        {
            return Result<ActionExecutionOutcome>.Failure(errCode, errMsg);
        }

        var isOwner = string.Equals(context.ApprovedByRole, WorkspaceRoles.Owner, StringComparison.Ordinal);

        var skusToResolve = parsed.Items
            .Where(i => !i.ProductId.HasValue && !string.IsNullOrWhiteSpace(i.Sku))
            .Select(i => i.Sku!.Trim().ToLowerInvariant())
            .Distinct()
            .ToList();

        Dictionary<string, Guid> productIdsBySku = new(StringComparer.OrdinalIgnoreCase);
        if (skusToResolve.Count > 0)
        {
            var matched = await _erpDb.ExecuteInTenantTransactionAsync(context.TenantId, token =>
                _erpDb.Products
                    .AsNoTracking()
                    .Where(p => p.TenantId == context.TenantId && skusToResolve.Contains(p.Sku.ToLower()))
                    .Select(p => new { p.Sku, p.Id })
                    .ToListAsync(token), ct).ConfigureAwait(false);

            foreach (var row in matched)
            {
                productIdsBySku[row.Sku] = row.Id;
            }
        }

        var commandItems = new List<CreatePurchaseRequestItemCommand>(parsed.Items.Count);
        foreach (var item in parsed.Items)
        {
            var resolvedProductId = item.ProductId;
            if (!resolvedProductId.HasValue && !string.IsNullOrWhiteSpace(item.Sku))
            {
                if (!productIdsBySku.TryGetValue(item.Sku.Trim(), out var bySku))
                {
                    return Result<ActionExecutionOutcome>.Failure("PRODUCT_NOT_FOUND", $"Product SKU '{item.Sku}' was not found.");
                }

                resolvedProductId = bySku;
            }

            if (!resolvedProductId.HasValue)
            {
                return Result<ActionExecutionOutcome>.Failure("PRODUCT_NOT_FOUND", "Purchase request item product could not be resolved.");
            }

            commandItems.Add(new CreatePurchaseRequestItemCommand(
                resolvedProductId.Value,
                item.QtyRequested,
                isOwner ? item.UnitCost : null));
        }

        var command = new CreatePurchaseRequestCommand(
            parsed.WarehouseId,
            parsed.SupplierId,
            commandItems,
            RequestNo: parsed.RequestNo,
            Source: PurchaseRequestSources.AiProposal,
            Reason: parsed.Reason ?? context.Summary,
            AutoApprove: true);

        var prResult = await _procurementService.CreatePurchaseRequestAsync(command, ct).ConfigureAwait(false);
        if (prResult.IsFailure || prResult.Value is null)
        {
            return Result<ActionExecutionOutcome>.Failure(
                prResult.ErrorCode ?? "CREATE_PR_FAILED",
                prResult.ErrorMessage ?? "Failed to create approved purchase request.");
        }

        var (requestNo, status, totalQty) = prResult.Value switch
        {
            PurchaseRequestFinancialDto fin => (fin.RequestNo, fin.Status, fin.TotalQty),
            PurchaseRequestOperationalDto op => (op.RequestNo, op.Status, op.TotalQty),
            _ => (string.Empty, PurchaseRequestStatuses.Approved, parsed.TotalQty)
        };

        var resultJson = JsonSerializer.Serialize(new
        {
            purchaseRequestId = prResult.Value.Id,
            requestNo,
            status,
            totalQty,
            source = PurchaseRequestSources.AiProposal,
            idempotencyKey = context.ExecutionIdempotencyKey
        });

        return Result<ActionExecutionOutcome>.Success(new ActionExecutionOutcome(
            prResult.Value.Id.ToString("D"),
            resultJson));
    }
}

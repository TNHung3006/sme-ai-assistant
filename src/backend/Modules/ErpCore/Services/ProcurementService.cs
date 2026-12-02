using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.ErpCore.Contracts;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Services;

public interface IProcurementService
{
    Task<Result<IPurchaseRequestDto>> CreatePurchaseRequestAsync(CreatePurchaseRequestCommand command, CancellationToken ct = default);
    Task<Result<IPurchaseRequestDto>> ApprovePurchaseRequestAsync(Guid purchaseRequestId, CancellationToken ct = default);
    Task<Result<IPurchaseRequestDto>> MarkOrderedAsync(Guid purchaseRequestId, CancellationToken ct = default);
    Task<Result<IPurchaseRequestDto>> CancelPurchaseRequestAsync(Guid purchaseRequestId, CancellationToken ct = default);
    Task<Result<IReadOnlyList<IPurchaseRequestDto>>> ListPurchaseRequestsAsync(CancellationToken ct = default);
    Task<Result<IPurchaseRequestDto>> GetPurchaseRequestAsync(Guid purchaseRequestId, CancellationToken ct = default);

    Task<Result<IGoodsReceiptDto>> CreateGoodsReceiptAsync(CreateGoodsReceiptRequest request, CancellationToken ct = default);
    Task<Result<IReadOnlyList<IGoodsReceiptDto>>> ListGoodsReceiptsAsync(CancellationToken ct = default);
    Task<Result<IGoodsReceiptDto>> GetGoodsReceiptAsync(Guid goodsReceiptId, CancellationToken ct = default);
}

public sealed class ProcurementService : IProcurementService
{
    private const decimal DefaultWarehousePrMaxQtyLimit = 50m;

    private readonly ErpDbContext _db;
    private readonly IdentityDbContext _identityDb;
    private readonly ITenantContext _tenantContext;
    private readonly TimeProvider _timeProvider;
    private readonly IAuditWriter _auditWriter;

    public ProcurementService(
        ErpDbContext db,
        IdentityDbContext identityDb,
        ITenantContext tenantContext,
        TimeProvider timeProvider,
        IAuditWriter auditWriter)
    {
        _db = db;
        _identityDb = identityDb;
        _tenantContext = tenantContext;
        _timeProvider = timeProvider;
        _auditWriter = auditWriter;
    }

    public async Task<Result<IReadOnlyList<IPurchaseRequestDto>>> ListPurchaseRequestsAsync(CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<IReadOnlyList<IPurchaseRequestDto>>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!CanReadProcurement(role))
        {
            return Result<IReadOnlyList<IPurchaseRequestDto>>.Failure("FORBIDDEN_ROLE", "SalesStaff cannot access purchase requests.");
        }

        var prs = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.PurchaseRequests
                .AsNoTracking()
                .Include(pr => pr.Supplier)
                .Include(pr => pr.Warehouse)
                .Include(pr => pr.Items)
                    .ThenInclude(i => i.Product)
                .Where(pr => pr.TenantId == tenantId)
                .OrderByDescending(pr => pr.CreatedAt)
                .ToListAsync(token), ct).ConfigureAwait(false);

        IReadOnlyList<IPurchaseRequestDto> dtos = prs.Select(pr => MapPurchaseRequestForRole(pr, role)).ToList();
        return Result<IReadOnlyList<IPurchaseRequestDto>>.Success(dtos);
    }

    public async Task<Result<IPurchaseRequestDto>> GetPurchaseRequestAsync(Guid purchaseRequestId, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<IPurchaseRequestDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!CanReadProcurement(role))
        {
            return Result<IPurchaseRequestDto>.Failure("FORBIDDEN_ROLE", "SalesStaff cannot access purchase requests.");
        }

        var pr = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.PurchaseRequests
                .AsNoTracking()
                .Include(p => p.Supplier)
                .Include(p => p.Warehouse)
                .Include(p => p.Items)
                    .ThenInclude(i => i.Product)
                .FirstOrDefaultAsync(p => p.Id == purchaseRequestId && p.TenantId == tenantId, token), ct).ConfigureAwait(false);

        return pr is null
            ? Result<IPurchaseRequestDto>.Failure("PURCHASE_REQUEST_NOT_FOUND", "Purchase request was not found.")
            : Result<IPurchaseRequestDto>.Success(MapPurchaseRequestForRole(pr, role));
    }

    public async Task<Result<IPurchaseRequestDto>> CreatePurchaseRequestAsync(
        CreatePurchaseRequestCommand command,
        CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<IPurchaseRequestDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!CanWriteProcurement(role))
        {
            return Result<IPurchaseRequestDto>.Failure("FORBIDDEN_ROLE", "Only Owner or WarehouseManager can create purchase requests.");
        }

        var source = string.IsNullOrWhiteSpace(command.Source) ? PurchaseRequestSources.Manual : command.Source.Trim();
        if (!PurchaseRequestSources.All.Contains(source))
        {
            return Result<IPurchaseRequestDto>.Failure("INVALID_PR_SOURCE", "Purchase request source must be Manual or AiProposal.");
        }

        if (command.Items is null || command.Items.Count == 0)
        {
            return Result<IPurchaseRequestDto>.Failure("EMPTY_PR_ITEMS", "Purchase request must contain at least one item.");
        }

        var isOwner = string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal);
        var seenProducts = new HashSet<Guid>();
        foreach (var item in command.Items)
        {
            if (item is null)
            {
                return Result<IPurchaseRequestDto>.Failure("EMPTY_PR_ITEMS", "Purchase request items cannot contain null entries.");
            }

            if (!isOwner && item.UnitCost.HasValue)
            {
                return Result<IPurchaseRequestDto>.Failure("UNIT_COST_FORBIDDEN", "Only Owner can specify unit cost on purchase requests.");
            }

            if (item.QtyRequested <= 0m)
            {
                return Result<IPurchaseRequestDto>.Failure("INVALID_QUANTITY", "Requested quantity must be greater than zero.");
            }

            if (item.UnitCost.HasValue && item.UnitCost.Value < 0m)
            {
                return Result<IPurchaseRequestDto>.Failure("INVALID_PRICE", "Unit cost cannot be negative.");
            }

            if (!seenProducts.Add(item.ProductId))
            {
                return Result<IPurchaseRequestDto>.Failure("DUPLICATE_PRODUCT_ITEM", "Duplicate product entries are not allowed on a purchase request.");
            }
        }

        var now = _timeProvider.GetUtcNow();
        if (!ErpServiceHelpers.TryResolveDocumentNumber(
            command.RequestNo,
            "PR",
            now,
            "INVALID_PR_NO",
            "Purchase request number",
            out var requestNo,
            out var docNoError))
        {
            return Result<IPurchaseRequestDto>.Failure(docNoError!.Value.Code, docNoError.Value.Message);
        }

        var requestNoLower = requestNo.ToLowerInvariant();

        var created = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var exists = await _db.PurchaseRequests
                .AnyAsync(p => p.TenantId == tenantId && p.RequestNo.ToLower() == requestNoLower, token)
                .ConfigureAwait(false);
            if (exists)
            {
                return Result<PurchaseRequest>.Failure("PURCHASE_REQUEST_NO_EXISTS", $"Purchase request '{requestNo}' already exists.");
            }

            var warehouse = await ErpServiceHelpers.ResolveWarehouseAsync(_db, tenantId, command.WarehouseId, token)
                .ConfigureAwait(false);
            if (warehouse is null)
            {
                return Result<PurchaseRequest>.Failure("WAREHOUSE_NOT_FOUND", "Warehouse was not found.");
            }

            Supplier? supplier = null;
            if (command.SupplierId.HasValue)
            {
                supplier = await _db.Suppliers
                    .AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Id == command.SupplierId.Value && s.TenantId == tenantId, token)
                    .ConfigureAwait(false);
                if (supplier is null)
                {
                    return Result<PurchaseRequest>.Failure("SUPPLIER_NOT_FOUND", "Supplier was not found.");
                }
            }

            var productIds = command.Items.Select(i => i.ProductId).ToList();
            var (products, productError) = await ErpServiceHelpers.LoadActiveProductsAsync(_db, tenantId, productIds, token)
                .ConfigureAwait(false);
            if (productError is not null || products is null)
            {
                return Result<PurchaseRequest>.Failure(productError!.Value.Code, productError.Value.Message);
            }

            var pr = new PurchaseRequest
            {
                TenantId = tenantId,
                RequestNo = requestNo,
                SupplierId = supplier?.Id,
                WarehouseId = warehouse.Id,
                Status = command.AutoApprove ? PurchaseRequestStatuses.Approved : PurchaseRequestStatuses.Draft,
                Source = source,
                Reason = ErpServiceHelpers.NormalizeOptional(command.Reason),
                CreatedBy = _tenantContext.UserId,
                ApprovedBy = command.AutoApprove ? _tenantContext.UserId : null,
                ApprovedAt = command.AutoApprove ? now : null,
                Version = 1L,
                CreatedAt = now,
                UpdatedAt = now
            };

            foreach (var itemCmd in command.Items)
            {
                var product = products[itemCmd.ProductId];
                var unitCost = ErpServiceHelpers.RoundMoney(itemCmd.UnitCost ?? product.CostPrice);
                var lineTotal = ErpServiceHelpers.RoundMoney(itemCmd.QtyRequested * unitCost);

                pr.Items.Add(new PurchaseRequestItem
                {
                    TenantId = tenantId,
                    PurchaseRequestId = pr.Id,
                    ProductId = product.Id,
                    QtyRequested = itemCmd.QtyRequested,
                    QtyReceived = 0m,
                    UnitCost = unitCost,
                    LineTotal = lineTotal,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }

            pr.TotalQty = pr.Items.Sum(i => i.QtyRequested);
            pr.EstimatedAmount = pr.Items.Sum(i => i.LineTotal);

            _db.PurchaseRequests.Add(pr);
            var saved = await ErpServiceHelpers.SaveUniqueAsync(
                _db,
                pr,
                "PURCHASE_REQUEST_NO_EXISTS",
                $"Purchase request '{requestNo}' already exists.",
                token).ConfigureAwait(false);

            if (saved.IsSuccess && saved.Value is not null)
            {
                saved.Value.Supplier = supplier;
                saved.Value.Warehouse = warehouse;
                foreach (var item in saved.Value.Items)
                {
                    item.Product = products[item.ProductId];
                }
            }

            return saved;
        }, maxAttempts: 5, retryOnUniqueViolation: false, ct).ConfigureAwait(false);

        if (created.IsFailure || created.Value is null)
        {
            return Result<IPurchaseRequestDto>.Failure(created.ErrorCode!, created.ErrorMessage!);
        }

        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            "PurchaseRequest.Created",
            "PurchaseRequest",
            created.Value.Id,
            new { created.Value.Id, created.Value.RequestNo, created.Value.Status, created.Value.Source, created.Value.TotalQty },
            now,
            ct).ConfigureAwait(false);

        return Result<IPurchaseRequestDto>.Success(MapPurchaseRequestForRole(created.Value, role));
    }

    public Task<Result<IPurchaseRequestDto>> ApprovePurchaseRequestAsync(Guid purchaseRequestId, CancellationToken ct = default)
        => TransitionPurchaseRequestStatusAsync(
            purchaseRequestId,
            allowedFrom: [PurchaseRequestStatuses.Draft],
            targetStatus: PurchaseRequestStatuses.Approved,
            auditAction: "PurchaseRequest.Approved",
            ct);

    public Task<Result<IPurchaseRequestDto>> MarkOrderedAsync(Guid purchaseRequestId, CancellationToken ct = default)
        => TransitionPurchaseRequestStatusAsync(
            purchaseRequestId,
            allowedFrom: [PurchaseRequestStatuses.Approved],
            targetStatus: PurchaseRequestStatuses.Ordered,
            auditAction: "PurchaseRequest.Ordered",
            ct);

    public Task<Result<IPurchaseRequestDto>> CancelPurchaseRequestAsync(Guid purchaseRequestId, CancellationToken ct = default)
        => TransitionPurchaseRequestStatusAsync(
            purchaseRequestId,
            allowedFrom: [PurchaseRequestStatuses.Draft, PurchaseRequestStatuses.Approved, PurchaseRequestStatuses.Ordered],
            targetStatus: PurchaseRequestStatuses.Cancelled,
            auditAction: "PurchaseRequest.Cancelled",
            ct);

    public async Task<Result<IReadOnlyList<IGoodsReceiptDto>>> ListGoodsReceiptsAsync(CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<IReadOnlyList<IGoodsReceiptDto>>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!CanReadProcurement(role))
        {
            return Result<IReadOnlyList<IGoodsReceiptDto>>.Failure("FORBIDDEN_ROLE", "SalesStaff cannot access goods receipts.");
        }

        var receipts = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.GoodsReceipts
                .AsNoTracking()
                .Include(gr => gr.PurchaseRequest)
                .Include(gr => gr.Warehouse)
                .Include(gr => gr.Supplier)
                .Include(gr => gr.Items)
                    .ThenInclude(i => i.Product)
                .Where(gr => gr.TenantId == tenantId)
                .OrderByDescending(gr => gr.ReceivedAt)
                .ToListAsync(token), ct).ConfigureAwait(false);

        IReadOnlyList<IGoodsReceiptDto> dtos = receipts.Select(gr => MapGoodsReceiptForRole(gr, role)).ToList();
        return Result<IReadOnlyList<IGoodsReceiptDto>>.Success(dtos);
    }

    public async Task<Result<IGoodsReceiptDto>> GetGoodsReceiptAsync(Guid goodsReceiptId, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<IGoodsReceiptDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!CanReadProcurement(role))
        {
            return Result<IGoodsReceiptDto>.Failure("FORBIDDEN_ROLE", "SalesStaff cannot access goods receipts.");
        }

        var receipt = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.GoodsReceipts
                .AsNoTracking()
                .Include(gr => gr.PurchaseRequest)
                .Include(gr => gr.Warehouse)
                .Include(gr => gr.Supplier)
                .Include(gr => gr.Items)
                    .ThenInclude(i => i.Product)
                .FirstOrDefaultAsync(gr => gr.Id == goodsReceiptId && gr.TenantId == tenantId, token), ct).ConfigureAwait(false);

        return receipt is null
            ? Result<IGoodsReceiptDto>.Failure("GOODS_RECEIPT_NOT_FOUND", "Goods receipt was not found.")
            : Result<IGoodsReceiptDto>.Success(MapGoodsReceiptForRole(receipt, role));
    }

    public async Task<Result<IGoodsReceiptDto>> CreateGoodsReceiptAsync(CreateGoodsReceiptRequest request, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<IGoodsReceiptDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!CanWriteProcurement(role))
        {
            return Result<IGoodsReceiptDto>.Failure("FORBIDDEN_ROLE", "Only Owner or WarehouseManager can create goods receipts.");
        }

        if (request.Items is null || request.Items.Count == 0)
        {
            return Result<IGoodsReceiptDto>.Failure("EMPTY_RECEIPT_ITEMS", "Goods receipt must contain at least one item.");
        }

        var isOwner = string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal);
        foreach (var item in request.Items)
        {
            if (item is null)
            {
                return Result<IGoodsReceiptDto>.Failure("EMPTY_RECEIPT_ITEMS", "Goods receipt items cannot contain null entries.");
            }

            if (!isOwner && item.UnitCost.HasValue)
            {
                return Result<IGoodsReceiptDto>.Failure("UNIT_COST_FORBIDDEN", "Only Owner can specify unit cost on goods receipts.");
            }

            if (item.QtyReceived <= 0m)
            {
                return Result<IGoodsReceiptDto>.Failure("INVALID_QUANTITY", "Received quantity must be greater than zero.");
            }

            if (item.UnitCost.HasValue && item.UnitCost.Value < 0m)
            {
                return Result<IGoodsReceiptDto>.Failure("INVALID_PRICE", "Unit cost cannot be negative.");
            }
        }

        var now = _timeProvider.GetUtcNow();
        if (!ErpServiceHelpers.TryResolveDocumentNumber(
            request.ReceiptNo,
            "GR",
            now,
            "INVALID_RECEIPT_NO",
            "Goods receipt number",
            out var receiptNo,
            out var docNoError))
        {
            return Result<IGoodsReceiptDto>.Failure(docNoError!.Value.Code, docNoError.Value.Message);
        }

        var receiptNoLower = receiptNo.ToLowerInvariant();

        var created = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var receiptNoExists = await _db.GoodsReceipts
                .AnyAsync(gr => gr.TenantId == tenantId && gr.ReceiptNo.ToLower() == receiptNoLower, token)
                .ConfigureAwait(false);
            if (receiptNoExists)
            {
                return Result<GoodsReceipt>.Failure("GOODS_RECEIPT_NO_EXISTS", $"Goods receipt '{receiptNo}' already exists.");
            }

            var pr = await _db.PurchaseRequests
                .Include(p => p.Warehouse)
                .Include(p => p.Supplier)
                .Include(p => p.Items)
                    .ThenInclude(i => i.Product)
                .FirstOrDefaultAsync(p => p.Id == request.PurchaseRequestId && p.TenantId == tenantId, token)
                .ConfigureAwait(false);
            if (pr is null)
            {
                return Result<GoodsReceipt>.Failure("PURCHASE_REQUEST_NOT_FOUND", "Purchase request was not found.");
            }

            if (pr.Status is not (PurchaseRequestStatuses.Approved or PurchaseRequestStatuses.Ordered or PurchaseRequestStatuses.PartiallyReceived))
            {
                return Result<GoodsReceipt>.Failure(
                    "INVALID_PR_STATUS",
                    "Goods receipts can only be created from Approved, Ordered, or PartiallyReceived purchase requests.");
            }

            Supplier? supplier = pr.Supplier;
            var supplierId = request.SupplierId ?? pr.SupplierId;
            if (request.SupplierId.HasValue && request.SupplierId != pr.SupplierId)
            {
                supplier = await _db.Suppliers
                    .AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Id == request.SupplierId.Value && s.TenantId == tenantId, token)
                    .ConfigureAwait(false);
                if (supplier is null)
                {
                    return Result<GoodsReceipt>.Failure("SUPPLIER_NOT_FOUND", "Supplier was not found.");
                }
            }

            var prItemsByProduct = pr.Items.ToDictionary(i => i.ProductId);
            var qtyByProduct = new Dictionary<Guid, decimal>();
            foreach (var itemReq in request.Items)
            {
                if (!prItemsByProduct.ContainsKey(itemReq.ProductId))
                {
                    return Result<GoodsReceipt>.Failure(
                        "PRODUCT_NOT_ON_PURCHASE_REQUEST",
                        "Received product does not belong to the referenced purchase request.");
                }

                qtyByProduct[itemReq.ProductId] = qtyByProduct.GetValueOrDefault(itemReq.ProductId) + itemReq.QtyReceived;
            }

            foreach (var (productId, incomingQty) in qtyByProduct)
            {
                var prItem = prItemsByProduct[productId];
                if (prItem.QtyReceived + incomingQty > prItem.QtyRequested)
                {
                    return Result<GoodsReceipt>.Failure(
                        "OVER_RECEIPT_NOT_ALLOWED",
                        "Total received quantity cannot exceed requested quantity on the purchase request.");
                }
            }

            var receipt = new GoodsReceipt
            {
                TenantId = tenantId,
                ReceiptNo = receiptNo,
                PurchaseRequestId = pr.Id,
                WarehouseId = pr.WarehouseId,
                SupplierId = supplierId,
                ReceivedAt = now,
                ReceivedBy = _tenantContext.UserId,
                Notes = ErpServiceHelpers.NormalizeOptional(request.Notes),
                CreatedAt = now,
                UpdatedAt = now
            };

            // Lock and update inventory balances in sorted ProductId order to prevent deadlocks
            var sortedProductIds = qtyByProduct.Keys.OrderBy(id => id).ToList();
            foreach (var productId in sortedProductIds)
            {
                var qtyToAdd = qtyByProduct[productId];
                var prItem = prItemsByProduct[productId];
                prItem.QtyReceived += qtyToAdd;
                prItem.UpdatedAt = now;

                var balance = await ErpServiceHelpers.LoadInventoryBalanceForUpdateAsync(
                    _db,
                    tenantId,
                    pr.WarehouseId,
                    productId,
                    token).ConfigureAwait(false);

                if (balance is null)
                {
                    _db.InventoryBalances.Add(new InventoryBalance
                    {
                        TenantId = tenantId,
                        WarehouseId = pr.WarehouseId,
                        ProductId = productId,
                        QtyOnHand = qtyToAdd,
                        QtyReserved = 0m,
                        Version = 1L,
                        CreatedAt = now,
                        UpdatedAt = now
                    });
                }
                else
                {
                    balance.QtyOnHand += qtyToAdd;
                    balance.Version += 1L;
                    balance.UpdatedAt = now;
                }
            }

            foreach (var itemReq in request.Items)
            {
                var prItem = prItemsByProduct[itemReq.ProductId];
                var unitCost = ErpServiceHelpers.RoundMoney(itemReq.UnitCost ?? prItem.UnitCost);

                receipt.Items.Add(new GoodsReceiptItem
                {
                    TenantId = tenantId,
                    GoodsReceiptId = receipt.Id,
                    ProductId = itemReq.ProductId,
                    QtyReceived = itemReq.QtyReceived,
                    UnitCost = unitCost,
                    CreatedAt = now,
                    UpdatedAt = now
                });

                _db.InventoryTransactions.Add(new InventoryTransaction
                {
                    TenantId = tenantId,
                    WarehouseId = pr.WarehouseId,
                    ProductId = itemReq.ProductId,
                    TxnType = InventoryTxnTypes.In,
                    QtyDelta = itemReq.QtyReceived,
                    UnitCost = unitCost,
                    RefType = InventoryRefTypes.GoodsReceipt,
                    RefId = receipt.Id,
                    OccurredAt = now,
                    CreatedBy = _tenantContext.UserId,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }

            pr.Status = pr.Items.All(i => i.QtyReceived >= i.QtyRequested)
                ? PurchaseRequestStatuses.Received
                : PurchaseRequestStatuses.PartiallyReceived;
            pr.Version += 1L;
            pr.UpdatedAt = now;

            _db.GoodsReceipts.Add(receipt);

            try
            {
                await _db.SaveChangesAsync(token).ConfigureAwait(false);
            }
            catch (DbUpdateException ex) when (ErpServiceHelpers.IsUniqueConstraintViolation(ex))
            {
                if (ErpServiceHelpers.IsInventoryBalanceUniqueViolation(ex))
                {
                    // Concurrent first-time InventoryBalance creation race -> rethrow so ExecuteWithConcurrencyRetryAsync retries.
                    throw;
                }

                _db.ChangeTracker.Clear();
                return Result<GoodsReceipt>.Failure("GOODS_RECEIPT_NO_EXISTS", $"Goods receipt '{receiptNo}' already exists.");
            }

            receipt.PurchaseRequest = pr;
            receipt.Warehouse = pr.Warehouse;
            receipt.Supplier = supplier;
            foreach (var item in receipt.Items)
            {
                item.Product = prItemsByProduct[item.ProductId].Product;
            }

            return Result<GoodsReceipt>.Success(receipt);
        }, maxAttempts: 16, retryOnUniqueViolation: true, ct).ConfigureAwait(false);

        if (created.IsFailure || created.Value is null)
        {
            return Result<IGoodsReceiptDto>.Failure(created.ErrorCode!, created.ErrorMessage!);
        }

        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            "GoodsReceipt.Created",
            "GoodsReceipt",
            created.Value.Id,
            new
            {
                created.Value.Id,
                created.Value.ReceiptNo,
                created.Value.PurchaseRequestId,
                PurchaseRequestStatus = created.Value.PurchaseRequest?.Status
            },
            now,
            ct).ConfigureAwait(false);

        return Result<IGoodsReceiptDto>.Success(MapGoodsReceiptForRole(created.Value, role));
    }

    private async Task<Result<IPurchaseRequestDto>> TransitionPurchaseRequestStatusAsync(
        Guid purchaseRequestId,
        string[] allowedFrom,
        string targetStatus,
        string auditAction,
        CancellationToken ct)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<IPurchaseRequestDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!CanWriteProcurement(role))
        {
            return Result<IPurchaseRequestDto>.Failure("FORBIDDEN_ROLE", "Only Owner or WarehouseManager can update purchase request status.");
        }

        decimal? warehousePrMaxQtyLimit = null;
        if (string.Equals(targetStatus, PurchaseRequestStatuses.Approved, StringComparison.Ordinal) &&
            string.Equals(role, WorkspaceRoles.WarehouseManager, StringComparison.Ordinal))
        {
            var settingsJson = await _identityDb.Tenants
                .AsNoTracking()
                .Where(t => t.Id == tenantId)
                .Select(t => t.SettingsJson)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);

            warehousePrMaxQtyLimit = ParseWarehousePrMaxQtyLimit(settingsJson);
        }

        var now = _timeProvider.GetUtcNow();

        var updated = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var pr = await _db.PurchaseRequests
                .Include(p => p.Supplier)
                .Include(p => p.Warehouse)
                .Include(p => p.Items)
                    .ThenInclude(i => i.Product)
                .FirstOrDefaultAsync(p => p.Id == purchaseRequestId && p.TenantId == tenantId, token)
                .ConfigureAwait(false);

            if (pr is null)
            {
                return Result<PurchaseRequest>.Failure("PURCHASE_REQUEST_NOT_FOUND", "Purchase request was not found.");
            }

            if (!allowedFrom.Contains(pr.Status, StringComparer.Ordinal))
            {
                return Result<PurchaseRequest>.Failure(
                    "INVALID_PR_STATUS",
                    $"Cannot transition purchase request from '{pr.Status}' to '{targetStatus}'.");
            }

            if (warehousePrMaxQtyLimit.HasValue && pr.TotalQty > warehousePrMaxQtyLimit.Value)
            {
                return Result<PurchaseRequest>.Failure(
                    "APPROVAL_ESCALATED_TO_OWNER",
                    $"Requested total quantity ({pr.TotalQty}) exceeds warehouse limit ({warehousePrMaxQtyLimit.Value}) and is escalated to Owner.");
            }

            pr.Status = targetStatus;
            if (string.Equals(targetStatus, PurchaseRequestStatuses.Approved, StringComparison.Ordinal))
            {
                pr.ApprovedBy = _tenantContext.UserId;
                pr.ApprovedAt = now;
            }

            pr.Version += 1L;
            pr.UpdatedAt = now;

            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return Result<PurchaseRequest>.Success(pr);
        }, maxAttempts: 8, retryOnUniqueViolation: false, ct).ConfigureAwait(false);

        if (updated.IsFailure || updated.Value is null)
        {
            return Result<IPurchaseRequestDto>.Failure(updated.ErrorCode!, updated.ErrorMessage!);
        }

        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            auditAction,
            "PurchaseRequest",
            updated.Value.Id,
            new { updated.Value.Id, updated.Value.RequestNo, updated.Value.Status },
            now,
            ct).ConfigureAwait(false);

        return Result<IPurchaseRequestDto>.Success(MapPurchaseRequestForRole(updated.Value, role));
    }

    private static bool CanReadProcurement(string role)
        => ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.Accountant, WorkspaceRoles.WarehouseManager);

    private static bool CanWriteProcurement(string role)
        => ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.WarehouseManager);

    private static decimal ParseWarehousePrMaxQtyLimit(string? settingsJson)
    {
        if (string.IsNullOrWhiteSpace(settingsJson))
        {
            return DefaultWarehousePrMaxQtyLimit;
        }

        try
        {
            using var doc = JsonDocument.Parse(settingsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!string.Equals(prop.Name, "warehouse_pr_max_qty_limit", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(prop.Name, "warehousePrMaxQtyLimit", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDecimal(out var numVal) && numVal > 0m)
                    {
                        return numVal;
                    }

                    if (prop.Value.ValueKind == JsonValueKind.String &&
                        decimal.TryParse(prop.Value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var strVal) &&
                        strVal > 0m)
                    {
                        return strVal;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Fall back to default limit on malformed tenant settings JSON.
        }

        return DefaultWarehousePrMaxQtyLimit;
    }

    private static IPurchaseRequestDto MapPurchaseRequestForRole(PurchaseRequest pr, string role)
    {
        if (string.Equals(role, WorkspaceRoles.WarehouseManager, StringComparison.Ordinal))
        {
            return new PurchaseRequestOperationalDto(
                pr.Id,
                pr.TenantId,
                pr.RequestNo,
                pr.SupplierId,
                pr.Supplier?.Name,
                pr.WarehouseId,
                pr.Warehouse?.Code ?? string.Empty,
                pr.Warehouse?.Name ?? string.Empty,
                pr.Status,
                pr.Source,
                pr.TotalQty,
                pr.Reason,
                pr.CreatedBy,
                pr.ApprovedBy,
                pr.ApprovedAt,
                pr.CreatedAt,
                pr.UpdatedAt,
                pr.Items.Select(i => new PurchaseRequestItemOperationalDto(
                    i.Id,
                    i.ProductId,
                    i.Product?.Sku ?? string.Empty,
                    i.Product?.Name ?? string.Empty,
                    i.QtyRequested,
                    i.QtyReceived)).ToList());
        }

        return new PurchaseRequestFinancialDto(
            pr.Id,
            pr.TenantId,
            pr.RequestNo,
            pr.SupplierId,
            pr.Supplier?.Name,
            pr.WarehouseId,
            pr.Warehouse?.Code ?? string.Empty,
            pr.Warehouse?.Name ?? string.Empty,
            pr.Status,
            pr.Source,
            pr.TotalQty,
            pr.EstimatedAmount,
            pr.Reason,
            pr.CreatedBy,
            pr.ApprovedBy,
            pr.ApprovedAt,
            pr.CreatedAt,
            pr.UpdatedAt,
            pr.Items.Select(i => new PurchaseRequestItemFinancialDto(
                i.Id,
                i.ProductId,
                i.Product?.Sku ?? string.Empty,
                i.Product?.Name ?? string.Empty,
                i.QtyRequested,
                i.QtyReceived,
                i.UnitCost,
                i.LineTotal)).ToList());
    }

    private static IGoodsReceiptDto MapGoodsReceiptForRole(GoodsReceipt gr, string role)
    {
        if (string.Equals(role, WorkspaceRoles.WarehouseManager, StringComparison.Ordinal))
        {
            return new GoodsReceiptOperationalDto(
                gr.Id,
                gr.TenantId,
                gr.ReceiptNo,
                gr.PurchaseRequestId,
                gr.PurchaseRequest?.RequestNo ?? string.Empty,
                gr.WarehouseId,
                gr.Warehouse?.Code ?? string.Empty,
                gr.Warehouse?.Name ?? string.Empty,
                gr.SupplierId,
                gr.Supplier?.Name,
                gr.ReceivedAt,
                gr.ReceivedBy,
                gr.Notes,
                gr.CreatedAt,
                gr.UpdatedAt,
                gr.Items.Select(i => new GoodsReceiptItemOperationalDto(
                    i.Id,
                    i.ProductId,
                    i.Product?.Sku ?? string.Empty,
                    i.Product?.Name ?? string.Empty,
                    i.QtyReceived)).ToList());
        }

        return new GoodsReceiptDto(
            gr.Id,
            gr.TenantId,
            gr.ReceiptNo,
            gr.PurchaseRequestId,
            gr.PurchaseRequest?.RequestNo ?? string.Empty,
            gr.WarehouseId,
            gr.Warehouse?.Code ?? string.Empty,
            gr.Warehouse?.Name ?? string.Empty,
            gr.SupplierId,
            gr.Supplier?.Name,
            gr.ReceivedAt,
            gr.ReceivedBy,
            gr.Notes,
            gr.CreatedAt,
            gr.UpdatedAt,
            gr.Items.Select(i => new GoodsReceiptItemDto(
                i.Id,
                i.ProductId,
                i.Product?.Sku ?? string.Empty,
                i.Product?.Name ?? string.Empty,
                i.QtyReceived,
                i.UnitCost)).ToList());
    }
}

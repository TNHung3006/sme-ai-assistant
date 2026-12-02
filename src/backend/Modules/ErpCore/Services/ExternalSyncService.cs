using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.ErpCore.Contracts;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Services;

/// <summary>
/// Executes idempotent external POS/ERP synchronization batches strictly scoped to the authenticated API key tenant.
/// Preserves the Hybrid Origin boundary: external orders never deduct inventory or auto-create invoices,
/// and BuiltInErp orders/invoices cannot be overwritten by ExternalSync.
/// </summary>
public interface IExternalSyncService
{
    Task<Result<ExternalSyncBatchResult>> SyncProductsAsync(SyncProductsRequest request, CancellationToken ct = default);
    Task<Result<ExternalSyncBatchResult>> SyncInventoryAsync(SyncInventoryRequest request, CancellationToken ct = default);
    Task<Result<ExternalSyncBatchResult>> SyncOrdersAsync(SyncOrdersRequest request, CancellationToken ct = default);
    Task<Result<ExternalSyncBatchResult>> SyncInvoicesAsync(SyncInvoicesRequest request, CancellationToken ct = default);
}

public sealed class ExternalSyncService : IExternalSyncService
{
    private const int MaxBatchSize = 500;
    private const string AuditActorApiSync = "ApiSync";

    private readonly ErpDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly TimeProvider _timeProvider;
    private readonly IAuditWriter _auditWriter;

    public ExternalSyncService(
        ErpDbContext db,
        ITenantContext tenantContext,
        TimeProvider timeProvider,
        IAuditWriter auditWriter)
    {
        _db = db;
        _tenantContext = tenantContext;
        _timeProvider = timeProvider;
        _auditWriter = auditWriter;
    }

    public async Task<Result<ExternalSyncBatchResult>> SyncProductsAsync(
        SyncProductsRequest request,
        CancellationToken ct = default)
    {
        if (!_tenantContext.TenantId.HasValue)
        {
            return Result<ExternalSyncBatchResult>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (request?.Items is null || request.Items.Count == 0)
        {
            return Result<ExternalSyncBatchResult>.Failure("EMPTY_SYNC_BATCH", "At least one product item is required.");
        }

        if (request.Items.Count > MaxBatchSize)
        {
            return Result<ExternalSyncBatchResult>.Failure("SYNC_BATCH_TOO_LARGE", $"Batch size cannot exceed {MaxBatchSize} items.");
        }

        var seenSkus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenExtRefs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in request.Items)
        {
            var sku = item.Sku?.Trim() ?? string.Empty;
            var name = item.Name?.Trim() ?? string.Empty;
            var extRef = ErpServiceHelpers.NormalizeOptional(item.ExternalRefId);

            if (string.IsNullOrWhiteSpace(sku) || sku.Length > 100)
            {
                return Result<ExternalSyncBatchResult>.Failure("INVALID_SKU", "Product SKU is required and cannot exceed 100 characters.");
            }

            if (string.IsNullOrWhiteSpace(name) || name.Length > 255)
            {
                return Result<ExternalSyncBatchResult>.Failure("INVALID_PRODUCT_NAME", "Product name is required and cannot exceed 255 characters.");
            }

            if (item.SalePrice < 0m || (item.CostPrice.HasValue && item.CostPrice.Value < 0m))
            {
                return Result<ExternalSyncBatchResult>.Failure("INVALID_PRICE", "Product prices cannot be negative.");
            }

            if ((item.ReorderPoint.HasValue && item.ReorderPoint.Value < 0m) || (item.LeadTimeDays.HasValue && item.LeadTimeDays.Value < 0))
            {
                return Result<ExternalSyncBatchResult>.Failure("INVALID_PRODUCT_THRESHOLD", "Reorder point and lead time days cannot be negative.");
            }

            if (!seenSkus.Add(sku) || (extRef is not null && !seenExtRefs.Add(extRef)))
            {
                return Result<ExternalSyncBatchResult>.Failure("DUPLICATE_BATCH_KEY", "Duplicate SKU or externalRefId within product sync batch.");
            }
        }

        var tenantId = _tenantContext.TenantId.Value;
        var now = _timeProvider.GetUtcNow();

        var result = await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var existing = await _db.Products
                .Where(p => p.TenantId == tenantId)
                .ToListAsync(token)
                .ConfigureAwait(false);

            var byExtRef = new Dictionary<string, Product>(StringComparer.Ordinal);
            var bySku = new Dictionary<string, Product>(StringComparer.OrdinalIgnoreCase);
            foreach (var prod in existing)
            {
                if (!string.IsNullOrWhiteSpace(prod.ExternalRefId))
                {
                    byExtRef.TryAdd(prod.ExternalRefId, prod);
                }

                bySku.TryAdd(prod.Sku, prod);
            }

            var inserted = 0;
            var updated = 0;
            var unchanged = 0;
            var summaries = new List<SyncedRecordSummary>(request.Items.Count);

            foreach (var item in request.Items)
            {
                var sku = item.Sku.Trim();
                var name = item.Name.Trim();
                var extRef = ErpServiceHelpers.NormalizeOptional(item.ExternalRefId);
                var category = ErpServiceHelpers.NormalizeOptional(item.Category);
                var unit = string.IsNullOrWhiteSpace(item.Unit) ? "pcs" : item.Unit.Trim();
                if (unit.Length > 50)
                {
                    return Result<ExternalSyncBatchResult>.Failure("INVALID_UNIT", "Product unit cannot exceed 50 characters.");
                }

                var salePrice = ErpServiceHelpers.RoundMoney(item.SalePrice);
                var costPrice = item.CostPrice.HasValue ? ErpServiceHelpers.RoundMoney(item.CostPrice.Value) : (decimal?)null;

                Product? target = null;
                if (extRef is not null)
                {
                    byExtRef.TryGetValue(extRef, out target);
                }

                target ??= bySku.GetValueOrDefault(sku);

                if (target is null)
                {
                    var product = new Product
                    {
                        TenantId = tenantId,
                        Sku = sku,
                        Name = name,
                        Category = category,
                        Unit = unit,
                        CostPrice = costPrice ?? 0m,
                        SalePrice = salePrice,
                        ReorderPoint = item.ReorderPoint ?? 0m,
                        LeadTimeDays = item.LeadTimeDays ?? 0,
                        IsActive = item.IsActive ?? true,
                        ExternalRefId = extRef,
                        CreatedAt = now,
                        UpdatedAt = now
                    };
                    _db.Products.Add(product);
                    bySku[product.Sku] = product;
                    if (extRef is not null)
                    {
                        byExtRef[extRef] = product;
                    }

                    inserted++;
                    summaries.Add(new SyncedRecordSummary(product.Id, product.Sku, product.ExternalRefId, "Inserted"));
                    continue;
                }

                if (!string.Equals(target.Sku, sku, StringComparison.OrdinalIgnoreCase) && bySku.ContainsKey(sku))
                {
                    return Result<ExternalSyncBatchResult>.Failure("PRODUCT_SKU_EXISTS", $"SKU '{sku}' conflicts with another product.");
                }

                var nextCost = costPrice ?? target.CostPrice;
                var nextCategory = item.Category is not null ? category : target.Category;
                var nextUnit = !string.IsNullOrWhiteSpace(item.Unit) ? unit : target.Unit;
                var nextReorder = item.ReorderPoint ?? target.ReorderPoint;
                var nextLeadTime = item.LeadTimeDays ?? target.LeadTimeDays;
                var nextActive = item.IsActive ?? target.IsActive;
                var nextExtRef = extRef ?? target.ExternalRefId;

                var isUnchanged = string.Equals(target.Sku, sku, StringComparison.Ordinal)
                    && string.Equals(target.Name, name, StringComparison.Ordinal)
                    && string.Equals(target.Category, nextCategory, StringComparison.Ordinal)
                    && string.Equals(target.Unit, nextUnit, StringComparison.Ordinal)
                    && target.CostPrice == nextCost
                    && target.SalePrice == salePrice
                    && target.ReorderPoint == nextReorder
                    && target.LeadTimeDays == nextLeadTime
                    && target.IsActive == nextActive
                    && string.Equals(target.ExternalRefId, nextExtRef, StringComparison.Ordinal);

                if (isUnchanged)
                {
                    unchanged++;
                    summaries.Add(new SyncedRecordSummary(target.Id, target.Sku, target.ExternalRefId, "Unchanged"));
                    continue;
                }

                bySku.Remove(target.Sku);
                target.Sku = sku;
                target.Name = name;
                target.Category = nextCategory;
                target.Unit = nextUnit;
                target.CostPrice = nextCost;
                target.SalePrice = salePrice;
                target.ReorderPoint = nextReorder;
                target.LeadTimeDays = nextLeadTime;
                target.IsActive = nextActive;
                target.ExternalRefId = nextExtRef;
                target.UpdatedAt = now;

                bySku[target.Sku] = target;
                if (!string.IsNullOrWhiteSpace(target.ExternalRefId))
                {
                    byExtRef[target.ExternalRefId] = target;
                }

                updated++;
                summaries.Add(new SyncedRecordSummary(target.Id, target.Sku, target.ExternalRefId, "Updated"));
            }

            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return Result<ExternalSyncBatchResult>.Success(new ExternalSyncBatchResult(
                "Products",
                request.Items.Count,
                inserted,
                updated,
                unchanged,
                summaries));
        }, ct).ConfigureAwait(false);

        if (result.IsSuccess && result.Value is not null)
        {
            await WriteSyncAuditAsync(tenantId, "ExternalSync.Products", "Product", result.Value, now, ct)
                .ConfigureAwait(false);
        }

        return result;
    }

    public async Task<Result<ExternalSyncBatchResult>> SyncInventoryAsync(
        SyncInventoryRequest request,
        CancellationToken ct = default)
    {
        if (!_tenantContext.TenantId.HasValue)
        {
            return Result<ExternalSyncBatchResult>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (request?.Items is null || request.Items.Count == 0)
        {
            return Result<ExternalSyncBatchResult>.Failure("EMPTY_SYNC_BATCH", "At least one inventory item is required.");
        }

        if (request.Items.Count > MaxBatchSize)
        {
            return Result<ExternalSyncBatchResult>.Failure("SYNC_BATCH_TOO_LARGE", $"Batch size cannot exceed {MaxBatchSize} items.");
        }

        foreach (var item in request.Items)
        {
            if (string.IsNullOrWhiteSpace(item.Sku))
            {
                return Result<ExternalSyncBatchResult>.Failure("INVALID_SKU", "SKU is required for inventory sync.");
            }

            if (item.QtyOnHand < 0m)
            {
                return Result<ExternalSyncBatchResult>.Failure("INVALID_QUANTITY", "qtyOnHand cannot be negative.");
            }

            if (item.UnitCost.HasValue && item.UnitCost.Value < 0m)
            {
                return Result<ExternalSyncBatchResult>.Failure("INVALID_PRICE", "unitCost cannot be negative.");
            }
        }

        var tenantId = _tenantContext.TenantId.Value;
        var now = _timeProvider.GetUtcNow();

        var result = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var warehouses = await _db.Warehouses
                .AsNoTracking()
                .Where(w => w.TenantId == tenantId)
                .ToListAsync(token)
                .ConfigureAwait(false);

            var defaultWarehouse = warehouses.FirstOrDefault(w => w.IsDefault);
            var warehousesByCode = warehouses.ToDictionary(w => w.Code.ToLowerInvariant(), w => w);

            var productsBySku = await _db.Products
                .AsNoTracking()
                .Where(p => p.TenantId == tenantId)
                .ToDictionaryAsync(p => p.Sku.ToLowerInvariant(), p => p, token)
                .ConfigureAwait(false);

            var resolved = new List<(Warehouse Warehouse, Product Product, decimal QtyOnHand, decimal? UnitCost)>(request.Items.Count);
            var seenKeys = new HashSet<(Guid WarehouseId, Guid ProductId)>();

            foreach (var item in request.Items)
            {
                var sku = item.Sku.Trim();
                if (!productsBySku.TryGetValue(sku.ToLowerInvariant(), out var product))
                {
                    return Result<ExternalSyncBatchResult>.Failure("PRODUCT_NOT_FOUND", $"Product SKU '{sku}' was not found.");
                }

                Warehouse? warehouse;
                var whCode = ErpServiceHelpers.NormalizeOptional(item.WarehouseCode);
                if (whCode is null)
                {
                    warehouse = defaultWarehouse;
                    if (warehouse is null)
                    {
                        return Result<ExternalSyncBatchResult>.Failure("WAREHOUSE_NOT_FOUND", "Default warehouse was not found.");
                    }
                }
                else if (!warehousesByCode.TryGetValue(whCode.ToLowerInvariant(), out warehouse))
                {
                    return Result<ExternalSyncBatchResult>.Failure("WAREHOUSE_NOT_FOUND", $"Warehouse '{whCode}' was not found.");
                }

                if (!seenKeys.Add((warehouse.Id, product.Id)))
                {
                    return Result<ExternalSyncBatchResult>.Failure("DUPLICATE_BATCH_KEY", $"Duplicate (warehouse, sku) for '{warehouse.Code}/{product.Sku}'.");
                }

                resolved.Add((warehouse, product, item.QtyOnHand, item.UnitCost));
            }

            var inserted = 0;
            var updated = 0;
            var unchanged = 0;
            var summaries = new List<SyncedRecordSummary>(resolved.Count);

            // Lock balances in deterministic (WarehouseId, ProductId) order to avoid deadlocks.
            foreach (var entry in resolved.OrderBy(r => r.Warehouse.Id).ThenBy(r => r.Product.Id))
            {
                var balance = await ErpServiceHelpers.LoadInventoryBalanceForUpdateAsync(
                    _db,
                    tenantId,
                    entry.Warehouse.Id,
                    entry.Product.Id,
                    token).ConfigureAwait(false);

                var currentReserved = balance?.QtyReserved ?? 0m;
                if (entry.QtyOnHand < currentReserved)
                {
                    return Result<ExternalSyncBatchResult>.Failure(
                        "INSUFFICIENT_STOCK",
                        $"Synced quantity ({entry.QtyOnHand}) for SKU '{entry.Product.Sku}' cannot be below reserved stock ({currentReserved}).");
                }

                var currentOnHand = balance?.QtyOnHand ?? 0m;
                var delta = entry.QtyOnHand - currentOnHand;

                if (balance is null)
                {
                    balance = new InventoryBalance
                    {
                        TenantId = tenantId,
                        WarehouseId = entry.Warehouse.Id,
                        ProductId = entry.Product.Id,
                        QtyOnHand = entry.QtyOnHand,
                        QtyReserved = 0m,
                        Version = 1L,
                        CreatedAt = now,
                        UpdatedAt = now
                    };
                    _db.InventoryBalances.Add(balance);
                    inserted++;
                    summaries.Add(new SyncedRecordSummary(balance.Id, $"{entry.Warehouse.Code}:{entry.Product.Sku}", null, "Inserted"));
                }
                else if (delta != 0m)
                {
                    balance.QtyOnHand = entry.QtyOnHand;
                    balance.Version += 1L;
                    balance.UpdatedAt = now;
                    updated++;
                    summaries.Add(new SyncedRecordSummary(balance.Id, $"{entry.Warehouse.Code}:{entry.Product.Sku}", null, "Updated"));
                }
                else
                {
                    unchanged++;
                    summaries.Add(new SyncedRecordSummary(balance.Id, $"{entry.Warehouse.Code}:{entry.Product.Sku}", null, "Unchanged"));
                }

                // Log ADJUST ExternalSync transaction ONLY when delta != 0.
                if (delta != 0m)
                {
                    _db.InventoryTransactions.Add(new InventoryTransaction
                    {
                        TenantId = tenantId,
                        WarehouseId = entry.Warehouse.Id,
                        ProductId = entry.Product.Id,
                        TxnType = InventoryTxnTypes.Adjust,
                        QtyDelta = delta,
                        UnitCost = entry.UnitCost.HasValue
                            ? ErpServiceHelpers.RoundMoney(entry.UnitCost.Value)
                            : entry.Product.CostPrice,
                        RefType = InventoryRefTypes.ExternalSync,
                        RefId = null,
                        OccurredAt = now,
                        CreatedBy = null,
                        CreatedAt = now,
                        UpdatedAt = now
                    });
                }
            }

            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return Result<ExternalSyncBatchResult>.Success(new ExternalSyncBatchResult(
                "Inventory",
                request.Items.Count,
                inserted,
                updated,
                unchanged,
                summaries));
        }, maxAttempts: 5, retryOnUniqueViolation: true, ct).ConfigureAwait(false);

        if (result.IsSuccess && result.Value is not null)
        {
            await WriteSyncAuditAsync(tenantId, "ExternalSync.Inventory", "InventoryBalance", result.Value, now, ct)
                .ConfigureAwait(false);
        }

        return result;
    }

    public async Task<Result<ExternalSyncBatchResult>> SyncOrdersAsync(
        SyncOrdersRequest request,
        CancellationToken ct = default)
    {
        if (!_tenantContext.TenantId.HasValue)
        {
            return Result<ExternalSyncBatchResult>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (request?.Items is null || request.Items.Count == 0)
        {
            return Result<ExternalSyncBatchResult>.Failure("EMPTY_SYNC_BATCH", "At least one order is required.");
        }

        if (request.Items.Count > MaxBatchSize)
        {
            return Result<ExternalSyncBatchResult>.Failure("SYNC_BATCH_TOO_LARGE", $"Batch size cannot exceed {MaxBatchSize} orders.");
        }

        var seenOrderNos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenExtRefs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var orderReq in request.Items)
        {
            var orderNo = orderReq.OrderNo?.Trim() ?? string.Empty;
            var extRef = ErpServiceHelpers.NormalizeOptional(orderReq.ExternalRefId);

            if (string.IsNullOrWhiteSpace(orderNo) || orderNo.Length > 100)
            {
                return Result<ExternalSyncBatchResult>.Failure("INVALID_ORDER_NO", "Order number is required and cannot exceed 100 characters.");
            }

            if (string.IsNullOrWhiteSpace(orderReq.CustomerCode))
            {
                return Result<ExternalSyncBatchResult>.Failure("CUSTOMER_NOT_FOUND", "Customer code is required.");
            }

            if (orderReq.DiscountAmount < 0m || orderReq.TaxAmount < 0m)
            {
                return Result<ExternalSyncBatchResult>.Failure("INVALID_AMOUNT", "Discount and tax amounts cannot be negative.");
            }

            if (orderReq.Items is null || orderReq.Items.Count == 0)
            {
                return Result<ExternalSyncBatchResult>.Failure("EMPTY_ORDER_ITEMS", $"Order '{orderNo}' must include at least one line item.");
            }

            foreach (var line in orderReq.Items)
            {
                if (string.IsNullOrWhiteSpace(line.Sku) && string.IsNullOrWhiteSpace(line.ExternalRefId))
                {
                    return Result<ExternalSyncBatchResult>.Failure("INVALID_SKU", "Each order line requires a product SKU or externalRefId.");
                }

                if (line.Qty <= 0m)
                {
                    return Result<ExternalSyncBatchResult>.Failure("INVALID_QUANTITY", "Order line quantity must be positive.");
                }

                if (line.UnitPrice < 0m || (line.UnitCost.HasValue && line.UnitCost.Value < 0m))
                {
                    return Result<ExternalSyncBatchResult>.Failure("INVALID_PRICE", "Order line price and cost cannot be negative.");
                }
            }

            if (!seenOrderNos.Add(orderNo) || (extRef is not null && !seenExtRefs.Add(extRef)))
            {
                return Result<ExternalSyncBatchResult>.Failure("DUPLICATE_BATCH_KEY", "Duplicate orderNo or externalRefId within order sync batch.");
            }
        }

        var tenantId = _tenantContext.TenantId.Value;
        var now = _timeProvider.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);

        var result = await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var warehouses = await _db.Warehouses
                .AsNoTracking()
                .Where(w => w.TenantId == tenantId)
                .ToListAsync(token)
                .ConfigureAwait(false);
            var defaultWarehouse = warehouses.FirstOrDefault(w => w.IsDefault);
            var warehousesByCode = warehouses.ToDictionary(w => w.Code.ToLowerInvariant(), w => w);

            var products = await _db.Products
                .AsNoTracking()
                .Where(p => p.TenantId == tenantId)
                .ToListAsync(token)
                .ConfigureAwait(false);
            var productsBySku = products.ToDictionary(p => p.Sku.ToLowerInvariant(), p => p);
            var productsByExtRef = products
                .Where(p => !string.IsNullOrWhiteSpace(p.ExternalRefId))
                .GroupBy(p => p.ExternalRefId!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            var customers = await _db.Customers
                .Where(c => c.TenantId == tenantId)
                .ToListAsync(token)
                .ConfigureAwait(false);
            var customersByCode = customers.ToDictionary(c => c.Code.ToLowerInvariant(), c => c);

            var existingOrders = await _db.SalesOrders
                .Include(o => o.Items)
                .Where(o => o.TenantId == tenantId)
                .ToListAsync(token)
                .ConfigureAwait(false);

            var byExtRef = new Dictionary<string, SalesOrder>(StringComparer.Ordinal);
            var byOrderNo = new Dictionary<string, SalesOrder>(StringComparer.OrdinalIgnoreCase);
            foreach (var ord in existingOrders)
            {
                if (!string.IsNullOrWhiteSpace(ord.ExternalRefId))
                {
                    byExtRef.TryAdd(ord.ExternalRefId, ord);
                }

                byOrderNo.TryAdd(ord.OrderNo, ord);
            }

            var inserted = 0;
            var updated = 0;
            var unchanged = 0;
            var summaries = new List<SyncedRecordSummary>(request.Items.Count);

            foreach (var orderReq in request.Items)
            {
                var orderNo = orderReq.OrderNo.Trim();
                var extRef = ErpServiceHelpers.NormalizeOptional(orderReq.ExternalRefId);

                var status = SalesOrderStatuses.Confirmed;
                if (!string.IsNullOrWhiteSpace(orderReq.Status))
                {
                    var matchedStatus = SalesOrderStatuses.All.FirstOrDefault(s =>
                        string.Equals(s, orderReq.Status.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (matchedStatus is null)
                    {
                        return Result<ExternalSyncBatchResult>.Failure("INVALID_ORDER_STATUS", $"Order status '{orderReq.Status}' is invalid.");
                    }

                    status = matchedStatus;
                }

                Warehouse? warehouse;
                var whCode = ErpServiceHelpers.NormalizeOptional(orderReq.WarehouseCode);
                if (whCode is null)
                {
                    warehouse = defaultWarehouse;
                    if (warehouse is null)
                    {
                        return Result<ExternalSyncBatchResult>.Failure("WAREHOUSE_NOT_FOUND", "Default warehouse was not found.");
                    }
                }
                else if (!warehousesByCode.TryGetValue(whCode.ToLowerInvariant(), out warehouse))
                {
                    return Result<ExternalSyncBatchResult>.Failure("WAREHOUSE_NOT_FOUND", $"Warehouse '{whCode}' was not found.");
                }

                var customer = ResolveOrCreateCustomer(
                    tenantId,
                    orderReq.CustomerCode,
                    orderReq.CustomerName,
                    customersByCode,
                    now,
                    out var custError);
                if (customer is null)
                {
                    return Result<ExternalSyncBatchResult>.Failure(custError!.Value.Code, custError.Value.Message);
                }

                var resolvedLines = new List<(Guid ProductId, decimal Qty, decimal UnitPrice, decimal UnitCost, decimal LineTotal)>(orderReq.Items!.Count);
                foreach (var line in orderReq.Items)
                {
                    Product? prod = null;
                    var lineExtRef = ErpServiceHelpers.NormalizeOptional(line.ExternalRefId);
                    if (lineExtRef is not null)
                    {
                        productsByExtRef.TryGetValue(lineExtRef, out prod);
                    }

                    if (prod is null && !string.IsNullOrWhiteSpace(line.Sku))
                    {
                        productsBySku.TryGetValue(line.Sku.Trim().ToLowerInvariant(), out prod);
                    }

                    if (prod is null)
                    {
                        return Result<ExternalSyncBatchResult>.Failure("PRODUCT_NOT_FOUND", $"Product '{line.Sku}' was not found.");
                    }

                    var unitPrice = ErpServiceHelpers.RoundMoney(line.UnitPrice);
                    var unitCost = ErpServiceHelpers.RoundMoney(line.UnitCost ?? prod.CostPrice);
                    var lineTotal = ErpServiceHelpers.RoundMoney(line.Qty * unitPrice);
                    resolvedLines.Add((prod.Id, line.Qty, unitPrice, unitCost, lineTotal));
                }

                SalesOrder? target = null;
                if (extRef is not null)
                {
                    byExtRef.TryGetValue(extRef, out target);
                }

                target ??= byOrderNo.GetValueOrDefault(orderNo);

                if (target is not null && string.Equals(target.Origin, OrderOrigins.BuiltInErp, StringComparison.Ordinal))
                {
                    return Result<ExternalSyncBatchResult>.Failure(
                        "ORDER_ORIGIN_CONFLICT",
                        $"Order '{target.OrderNo}' belongs to BuiltInErp and cannot be overwritten by ExternalSync.");
                }

                var orderDate = orderReq.OrderDate ?? today;
                var discount = ErpServiceHelpers.RoundMoney(orderReq.DiscountAmount);
                var tax = ErpServiceHelpers.RoundMoney(orderReq.TaxAmount);
                var subtotal = resolvedLines.Sum(l => l.LineTotal);
                var totalAmount = subtotal - discount + tax;
                var totalCost = ErpServiceHelpers.RoundMoney(resolvedLines.Sum(l => l.Qty * l.UnitCost));

                if (target is null)
                {
                    var order = new SalesOrder
                    {
                        TenantId = tenantId,
                        OrderNo = orderNo,
                        CustomerId = customer.Id,
                        SalesRepId = null,
                        WarehouseId = warehouse.Id,
                        OrderDate = orderDate,
                        Origin = OrderOrigins.ExternalSync,
                        Status = status,
                        Subtotal = subtotal,
                        DiscountAmount = discount,
                        TaxAmount = tax,
                        TotalAmount = totalAmount,
                        TotalCost = totalCost,
                        ExternalRefId = extRef,
                        Version = 1L,
                        CreatedAt = now,
                        UpdatedAt = now
                    };

                    foreach (var l in resolvedLines)
                    {
                        order.Items.Add(new SalesOrderItem
                        {
                            TenantId = tenantId,
                            SalesOrderId = order.Id,
                            ProductId = l.ProductId,
                            Qty = l.Qty,
                            UnitPrice = l.UnitPrice,
                            UnitCost = l.UnitCost,
                            LineTotal = l.LineTotal,
                            CreatedAt = now,
                            UpdatedAt = now
                        });
                    }

                    _db.SalesOrders.Add(order);
                    byOrderNo[order.OrderNo] = order;
                    if (extRef is not null)
                    {
                        byExtRef[extRef] = order;
                    }

                    inserted++;
                    summaries.Add(new SyncedRecordSummary(order.Id, order.OrderNo, order.ExternalRefId, "Inserted"));
                    continue;
                }

                if (!string.Equals(target.OrderNo, orderNo, StringComparison.OrdinalIgnoreCase) && byOrderNo.ContainsKey(orderNo))
                {
                    return Result<ExternalSyncBatchResult>.Failure(
                        "ORDER_NO_EXISTS",
                        $"Order number '{orderNo}' conflicts with another order.");
                }

                var nextExtRef = extRef ?? target.ExternalRefId;
                if (IsOrderUnchanged(target, orderNo, customer.Id, warehouse.Id, orderDate, status, discount, tax, nextExtRef, resolvedLines))
                {
                    unchanged++;
                    summaries.Add(new SyncedRecordSummary(target.Id, target.OrderNo, target.ExternalRefId, "Unchanged"));
                    continue;
                }

                byOrderNo.Remove(target.OrderNo);
                _db.SalesOrderItems.RemoveRange(target.Items);
                target.Items.Clear();

                target.OrderNo = orderNo;
                target.CustomerId = customer.Id;
                target.WarehouseId = warehouse.Id;
                target.OrderDate = orderDate;
                target.Origin = OrderOrigins.ExternalSync;
                target.Status = status;
                target.Subtotal = subtotal;
                target.DiscountAmount = discount;
                target.TaxAmount = tax;
                target.TotalAmount = totalAmount;
                target.TotalCost = totalCost;
                target.ExternalRefId = nextExtRef;
                target.Version += 1L;
                target.UpdatedAt = now;

                foreach (var l in resolvedLines)
                {
                    var item = new SalesOrderItem
                    {
                        TenantId = tenantId,
                        SalesOrderId = target.Id,
                        ProductId = l.ProductId,
                        Qty = l.Qty,
                        UnitPrice = l.UnitPrice,
                        UnitCost = l.UnitCost,
                        LineTotal = l.LineTotal,
                        CreatedAt = now,
                        UpdatedAt = now
                    };
                    target.Items.Add(item);
                    _db.SalesOrderItems.Add(item);
                }

                byOrderNo[target.OrderNo] = target;
                if (!string.IsNullOrWhiteSpace(target.ExternalRefId))
                {
                    byExtRef[target.ExternalRefId] = target;
                }

                updated++;
                summaries.Add(new SyncedRecordSummary(target.Id, target.OrderNo, target.ExternalRefId, "Updated"));
            }

            // CRITICAL HYBRID ORIGIN INVARIANT:
            // ExternalSync order sync MUST NEVER modify inventory_balances, inventory_transactions, or invoices.
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return Result<ExternalSyncBatchResult>.Success(new ExternalSyncBatchResult(
                "Orders",
                request.Items.Count,
                inserted,
                updated,
                unchanged,
                summaries));
        }, ct).ConfigureAwait(false);

        if (result.IsSuccess && result.Value is not null)
        {
            await WriteSyncAuditAsync(tenantId, "ExternalSync.Orders", "SalesOrder", result.Value, now, ct)
                .ConfigureAwait(false);
        }

        return result;
    }

    public async Task<Result<ExternalSyncBatchResult>> SyncInvoicesAsync(
        SyncInvoicesRequest request,
        CancellationToken ct = default)
    {
        if (!_tenantContext.TenantId.HasValue)
        {
            return Result<ExternalSyncBatchResult>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (request?.Items is null || request.Items.Count == 0)
        {
            return Result<ExternalSyncBatchResult>.Failure("EMPTY_SYNC_BATCH", "At least one invoice is required.");
        }

        if (request.Items.Count > MaxBatchSize)
        {
            return Result<ExternalSyncBatchResult>.Failure("SYNC_BATCH_TOO_LARGE", $"Batch size cannot exceed {MaxBatchSize} invoices.");
        }

        var seenInvoiceNos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenExtRefs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var invReq in request.Items)
        {
            var invoiceNo = invReq.InvoiceNo?.Trim() ?? string.Empty;
            var extRef = ErpServiceHelpers.NormalizeOptional(invReq.ExternalRefId);

            if (string.IsNullOrWhiteSpace(invoiceNo) || invoiceNo.Length > 100)
            {
                return Result<ExternalSyncBatchResult>.Failure("INVALID_INVOICE_NO", "Invoice number is required and cannot exceed 100 characters.");
            }

            if (string.IsNullOrWhiteSpace(invReq.CustomerCode))
            {
                return Result<ExternalSyncBatchResult>.Failure("CUSTOMER_NOT_FOUND", "Customer code is required.");
            }

            var paid = invReq.PaidAmount ?? 0m;
            if (invReq.TotalAmount < 0m || paid < 0m)
            {
                return Result<ExternalSyncBatchResult>.Failure("INVALID_PRICE", "Invoice amounts cannot be negative.");
            }

            if (paid > invReq.TotalAmount)
            {
                return Result<ExternalSyncBatchResult>.Failure("PAYMENT_EXCEEDS_BALANCE", "Paid amount cannot exceed total amount.");
            }

            if (!seenInvoiceNos.Add(invoiceNo) || (extRef is not null && !seenExtRefs.Add(extRef)))
            {
                return Result<ExternalSyncBatchResult>.Failure("DUPLICATE_BATCH_KEY", "Duplicate invoiceNo or externalRefId within invoice sync batch.");
            }
        }

        var tenantId = _tenantContext.TenantId.Value;
        var now = _timeProvider.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);

        var result = await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var customers = await _db.Customers
                .Where(c => c.TenantId == tenantId)
                .ToListAsync(token)
                .ConfigureAwait(false);
            var customersByCode = customers.ToDictionary(c => c.Code.ToLowerInvariant(), c => c);

            var orders = await _db.SalesOrders
                .AsNoTracking()
                .Where(o => o.TenantId == tenantId)
                .Select(o => new { o.Id, o.OrderNo, o.ExternalRefId })
                .ToListAsync(token)
                .ConfigureAwait(false);
            var ordersByNo = orders.ToDictionary(o => o.OrderNo.ToLowerInvariant(), o => o.Id);
            var ordersByExtRef = orders
                .Where(o => !string.IsNullOrWhiteSpace(o.ExternalRefId))
                .GroupBy(o => o.ExternalRefId!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.Ordinal);

            var existing = await _db.Invoices
                .Where(i => i.TenantId == tenantId)
                .ToListAsync(token)
                .ConfigureAwait(false);

            var byExtRef = new Dictionary<string, Invoice>(StringComparer.Ordinal);
            var byInvoiceNo = new Dictionary<string, Invoice>(StringComparer.OrdinalIgnoreCase);
            foreach (var inv in existing)
            {
                if (!string.IsNullOrWhiteSpace(inv.ExternalRefId))
                {
                    byExtRef.TryAdd(inv.ExternalRefId, inv);
                }

                byInvoiceNo.TryAdd(inv.InvoiceNo, inv);
            }

            var inserted = 0;
            var updated = 0;
            var unchanged = 0;
            var summaries = new List<SyncedRecordSummary>(request.Items.Count);

            foreach (var invReq in request.Items)
            {
                var invoiceNo = invReq.InvoiceNo.Trim();
                var extRef = ErpServiceHelpers.NormalizeOptional(invReq.ExternalRefId);

                var customer = ResolveOrCreateCustomer(
                    tenantId,
                    invReq.CustomerCode,
                    invReq.CustomerName,
                    customersByCode,
                    now,
                    out var custError);
                if (customer is null)
                {
                    return Result<ExternalSyncBatchResult>.Failure(custError!.Value.Code, custError.Value.Message);
                }

                Guid? salesOrderId = null;
                var orderExtRef = ErpServiceHelpers.NormalizeOptional(invReq.OrderExternalRefId);
                var orderNo = ErpServiceHelpers.NormalizeOptional(invReq.OrderNo);
                if (orderExtRef is not null)
                {
                    if (!ordersByExtRef.TryGetValue(orderExtRef, out var foundByExt))
                    {
                        return Result<ExternalSyncBatchResult>.Failure("ORDER_NOT_FOUND", $"Sales order '{orderExtRef}' was not found.");
                    }

                    salesOrderId = foundByExt;
                }
                else if (orderNo is not null)
                {
                    if (!ordersByNo.TryGetValue(orderNo.ToLowerInvariant(), out var foundByNo))
                    {
                        return Result<ExternalSyncBatchResult>.Failure("ORDER_NOT_FOUND", $"Sales order '{orderNo}' was not found.");
                    }

                    salesOrderId = foundByNo;
                }

                var issueDate = invReq.IssueDate ?? today;
                var dueDate = invReq.DueDate ?? issueDate.AddDays(15);
                if (dueDate < issueDate)
                {
                    return Result<ExternalSyncBatchResult>.Failure("INVALID_DATE", "Due date cannot precede issue date.");
                }

                var totalAmount = ErpServiceHelpers.RoundMoney(invReq.TotalAmount);
                var paidAmount = ErpServiceHelpers.RoundMoney(invReq.PaidAmount ?? 0m);
                if (paidAmount > totalAmount)
                {
                    return Result<ExternalSyncBatchResult>.Failure("PAYMENT_EXCEEDS_BALANCE", "Paid amount cannot exceed total amount.");
                }

                string status;
                if (!string.IsNullOrWhiteSpace(invReq.Status))
                {
                    var matched = InvoiceStatuses.All.FirstOrDefault(s =>
                        string.Equals(s, invReq.Status.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (matched is null)
                    {
                        return Result<ExternalSyncBatchResult>.Failure("INVALID_INVOICE_STATUS", $"Invoice status '{invReq.Status}' is invalid.");
                    }

                    status = matched;
                }
                else
                {
                    status = totalAmount > 0m && paidAmount >= totalAmount
                        ? InvoiceStatuses.Paid
                        : paidAmount > 0m
                            ? InvoiceStatuses.PartiallyPaid
                            : InvoiceStatuses.Unpaid;
                }

                Invoice? target = null;
                if (extRef is not null)
                {
                    byExtRef.TryGetValue(extRef, out target);
                }

                target ??= byInvoiceNo.GetValueOrDefault(invoiceNo);

                if (target is not null && string.Equals(target.Origin, OrderOrigins.BuiltInErp, StringComparison.Ordinal))
                {
                    return Result<ExternalSyncBatchResult>.Failure(
                        "INVOICE_ORIGIN_CONFLICT",
                        $"Invoice '{target.InvoiceNo}' belongs to BuiltInErp and cannot be overwritten by ExternalSync.");
                }

                if (target is null)
                {
                    var invoice = new Invoice
                    {
                        TenantId = tenantId,
                        InvoiceNo = invoiceNo,
                        SalesOrderId = salesOrderId,
                        CustomerId = customer.Id,
                        IssueDate = issueDate,
                        DueDate = dueDate,
                        TotalAmount = totalAmount,
                        PaidAmount = paidAmount,
                        Status = status,
                        Origin = OrderOrigins.ExternalSync,
                        ExternalRefId = extRef,
                        Version = 1L,
                        CreatedAt = now,
                        UpdatedAt = now
                    };
                    _db.Invoices.Add(invoice);
                    byInvoiceNo[invoice.InvoiceNo] = invoice;
                    if (extRef is not null)
                    {
                        byExtRef[extRef] = invoice;
                    }

                    inserted++;
                    summaries.Add(new SyncedRecordSummary(invoice.Id, invoice.InvoiceNo, invoice.ExternalRefId, "Inserted"));
                    continue;
                }

                if (!string.Equals(target.InvoiceNo, invoiceNo, StringComparison.OrdinalIgnoreCase) && byInvoiceNo.ContainsKey(invoiceNo))
                {
                    return Result<ExternalSyncBatchResult>.Failure(
                        "INVOICE_NO_EXISTS",
                        $"Invoice number '{invoiceNo}' conflicts with another invoice.");
                }

                var nextExtRef = extRef ?? target.ExternalRefId;
                var isUnchanged = string.Equals(target.InvoiceNo, invoiceNo, StringComparison.Ordinal)
                    && target.SalesOrderId == salesOrderId
                    && target.CustomerId == customer.Id
                    && target.IssueDate == issueDate
                    && target.DueDate == dueDate
                    && target.TotalAmount == totalAmount
                    && target.PaidAmount == paidAmount
                    && string.Equals(target.Status, status, StringComparison.Ordinal)
                    && string.Equals(target.Origin, OrderOrigins.ExternalSync, StringComparison.Ordinal)
                    && string.Equals(target.ExternalRefId, nextExtRef, StringComparison.Ordinal);

                if (isUnchanged)
                {
                    unchanged++;
                    summaries.Add(new SyncedRecordSummary(target.Id, target.InvoiceNo, target.ExternalRefId, "Unchanged"));
                    continue;
                }

                byInvoiceNo.Remove(target.InvoiceNo);
                target.InvoiceNo = invoiceNo;
                target.SalesOrderId = salesOrderId;
                target.CustomerId = customer.Id;
                target.IssueDate = issueDate;
                target.DueDate = dueDate;
                target.TotalAmount = totalAmount;
                target.PaidAmount = paidAmount;
                target.Status = status;
                target.Origin = OrderOrigins.ExternalSync;
                target.ExternalRefId = nextExtRef;
                target.Version += 1L;
                target.UpdatedAt = now;

                byInvoiceNo[target.InvoiceNo] = target;
                if (!string.IsNullOrWhiteSpace(target.ExternalRefId))
                {
                    byExtRef[target.ExternalRefId] = target;
                }

                updated++;
                summaries.Add(new SyncedRecordSummary(target.Id, target.InvoiceNo, target.ExternalRefId, "Updated"));
            }

            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return Result<ExternalSyncBatchResult>.Success(new ExternalSyncBatchResult(
                "Invoices",
                request.Items.Count,
                inserted,
                updated,
                unchanged,
                summaries));
        }, ct).ConfigureAwait(false);

        if (result.IsSuccess && result.Value is not null)
        {
            await WriteSyncAuditAsync(tenantId, "ExternalSync.Invoices", "Invoice", result.Value, now, ct)
                .ConfigureAwait(false);
        }

        return result;
    }

    private Customer? ResolveOrCreateCustomer(
        Guid tenantId,
        string rawCode,
        string? rawName,
        Dictionary<string, Customer> customersByCode,
        DateTimeOffset now,
        out (string Code, string Message)? error)
    {
        var code = rawCode.Trim();
        if (customersByCode.TryGetValue(code.ToLowerInvariant(), out var existing))
        {
            error = null;
            return existing;
        }

        var name = ErpServiceHelpers.NormalizeOptional(rawName);
        if (name is null)
        {
            error = ("CUSTOMER_NOT_FOUND", $"Customer '{code}' was not found.");
            return null;
        }

        if (code.Length > 50 || name.Length > 255)
        {
            error = ("INVALID_CUSTOMER", "Customer code or name exceeds maximum length.");
            return null;
        }

        var created = new Customer
        {
            TenantId = tenantId,
            Code = code,
            Name = name,
            CreatedAt = now,
            UpdatedAt = now
        };
        _db.Customers.Add(created);
        customersByCode[code.ToLowerInvariant()] = created;
        error = null;
        return created;
    }

    private static bool IsOrderUnchanged(
        SalesOrder existing,
        string orderNo,
        Guid customerId,
        Guid warehouseId,
        DateOnly orderDate,
        string status,
        decimal discount,
        decimal tax,
        string? externalRefId,
        List<(Guid ProductId, decimal Qty, decimal UnitPrice, decimal UnitCost, decimal LineTotal)> nextLines)
    {
        if (!string.Equals(existing.OrderNo, orderNo, StringComparison.Ordinal)
            || existing.CustomerId != customerId
            || existing.WarehouseId != warehouseId
            || existing.OrderDate != orderDate
            || !string.Equals(existing.Origin, OrderOrigins.ExternalSync, StringComparison.Ordinal)
            || !string.Equals(existing.Status, status, StringComparison.Ordinal)
            || existing.DiscountAmount != discount
            || existing.TaxAmount != tax
            || !string.Equals(existing.ExternalRefId, externalRefId, StringComparison.Ordinal)
            || existing.Items.Count != nextLines.Count)
        {
            return false;
        }

        var curOrdered = existing.Items
            .OrderBy(i => i.ProductId)
            .ThenBy(i => i.Qty)
            .ThenBy(i => i.UnitPrice)
            .ThenBy(i => i.UnitCost)
            .ToList();
        var nxtOrdered = nextLines
            .OrderBy(i => i.ProductId)
            .ThenBy(i => i.Qty)
            .ThenBy(i => i.UnitPrice)
            .ThenBy(i => i.UnitCost)
            .ToList();

        for (var i = 0; i < nxtOrdered.Count; i++)
        {
            var cur = curOrdered[i];
            var nxt = nxtOrdered[i];
            if (cur.ProductId != nxt.ProductId
                || cur.Qty != nxt.Qty
                || cur.UnitPrice != nxt.UnitPrice
                || cur.UnitCost != nxt.UnitCost
                || cur.LineTotal != nxt.LineTotal)
            {
                return false;
            }
        }

        return true;
    }

    private Task WriteSyncAuditAsync(
        Guid tenantId,
        string action,
        string entityType,
        ExternalSyncBatchResult batchResult,
        DateTimeOffset occurredAt,
        CancellationToken ct)
    {
        return _auditWriter.WriteAsync(new AuditEntry(
            tenantId,
            null,
            AuditActorApiSync,
            action,
            entityType,
            null,
            PayloadAfterJson: JsonSerializer.Serialize(new
            {
                batchResult.EntityType,
                batchResult.TotalReceived,
                batchResult.Inserted,
                batchResult.Updated,
                batchResult.Unchanged
            }),
            OccurredAt: occurredAt), ct);
    }
}

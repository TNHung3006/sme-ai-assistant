using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.ErpCore.Contracts;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Services;

public interface ISalesOrderService
{
    Task<Result<IReadOnlyList<ISalesOrderDto>>> ListOrdersAsync(CancellationToken ct = default);
    Task<Result<ISalesOrderDto>> GetOrderAsync(Guid orderId, CancellationToken ct = default);
    Task<Result<ISalesOrderDto>> CreateDraftAsync(CreateSalesOrderRequest request, CancellationToken ct = default);
    Task<Result<ISalesOrderDto>> ConfirmOrderAsync(Guid orderId, CancellationToken ct = default);
    Task<Result<ISalesOrderDto>> CompleteOrderAsync(Guid orderId, CancellationToken ct = default);
    Task<Result<ISalesOrderDto>> CancelOrderAsync(Guid orderId, CancellationToken ct = default);
}

public sealed class SalesOrderService : ISalesOrderService
{
    private readonly ErpDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly TimeProvider _timeProvider;
    private readonly IAuditWriter _auditWriter;

    public SalesOrderService(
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

    public async Task<Result<IReadOnlyList<ISalesOrderDto>>> ListOrdersAsync(CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<IReadOnlyList<ISalesOrderDto>>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        var isSalesStaff = string.Equals(role, WorkspaceRoles.SalesStaff, StringComparison.Ordinal);
        if (isSalesStaff && !_tenantContext.UserId.HasValue)
        {
            return Result<IReadOnlyList<ISalesOrderDto>>.Failure("TENANT_CONTEXT_MISSING", "Authenticated user context is required.");
        }

        var (orders, invoiceLookup) = await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var query = _db.SalesOrders
                .AsNoTracking()
                .Include(o => o.Customer)
                .Include(o => o.Warehouse)
                .Include(o => o.Items)
                    .ThenInclude(i => i.Product)
                .Where(o => o.TenantId == tenantId);

            if (isSalesStaff)
            {
                var repId = _tenantContext.UserId!.Value;
                query = query.Where(o => o.SalesRepId == repId);
            }

            var loadedOrders = await query
                .OrderByDescending(o => o.OrderDate)
                .ThenByDescending(o => o.CreatedAt)
                .ToListAsync(token)
                .ConfigureAwait(false);

            var invoicesByOrder = new Dictionary<Guid, Guid>();
            if (ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.Accountant) && loadedOrders.Count > 0)
            {
                var orderIds = loadedOrders.Select(o => o.Id).ToList();
                var linkedInvoices = await _db.Invoices
                    .AsNoTracking()
                    .Where(i => i.TenantId == tenantId && i.SalesOrderId.HasValue && orderIds.Contains(i.SalesOrderId.Value))
                    .OrderByDescending(i => i.CreatedAt)
                    .Select(i => new { OrderId = i.SalesOrderId!.Value, i.Id })
                    .ToListAsync(token)
                    .ConfigureAwait(false);

                foreach (var inv in linkedInvoices)
                {
                    invoicesByOrder.TryAdd(inv.OrderId, inv.Id);
                }
            }

            return (loadedOrders, invoicesByOrder);
        }, ct).ConfigureAwait(false);

        IReadOnlyList<ISalesOrderDto> dtos = orders
            .Select(o => MapOrderForRole(o, role, invoiceLookup.TryGetValue(o.Id, out var invId) ? invId : null))
            .ToList();

        return Result<IReadOnlyList<ISalesOrderDto>>.Success(dtos);
    }

    public async Task<Result<ISalesOrderDto>> GetOrderAsync(Guid orderId, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<ISalesOrderDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        var (order, invoiceId) = await _db.ExecuteInTenantTransactionAsync<(SalesOrder? Order, Guid? InvoiceId)>(tenantId, async token =>
        {
            var loaded = await _db.SalesOrders
                .AsNoTracking()
                .Include(o => o.Customer)
                .Include(o => o.Warehouse)
                .Include(o => o.Items)
                    .ThenInclude(i => i.Product)
                .FirstOrDefaultAsync(o => o.Id == orderId && o.TenantId == tenantId, token)
                .ConfigureAwait(false);

            if (loaded is null)
            {
                return (null, null);
            }

            Guid? linkedInvoiceId = null;
            if (ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.Accountant))
            {
                linkedInvoiceId = await _db.Invoices
                    .AsNoTracking()
                    .Where(i => i.TenantId == tenantId && i.SalesOrderId == loaded.Id)
                    .OrderByDescending(i => i.CreatedAt)
                    .Select(i => (Guid?)i.Id)
                    .FirstOrDefaultAsync(token)
                    .ConfigureAwait(false);
            }

            return (loaded, linkedInvoiceId);
        }, ct).ConfigureAwait(false);

        if (order is null)
        {
            return Result<ISalesOrderDto>.Failure("ORDER_NOT_FOUND", "Sales order was not found.");
        }

        if (!CanSalesRepAccessOrder(role, order))
        {
            return Result<ISalesOrderDto>.Failure("FORBIDDEN_ROLE", "SalesStaff can only view their own sales orders.");
        }

        return Result<ISalesOrderDto>.Success(MapOrderForRole(order, role, invoiceId));
    }

    public async Task<Result<ISalesOrderDto>> CreateDraftAsync(CreateSalesOrderRequest request, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<ISalesOrderDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.SalesStaff))
        {
            return Result<ISalesOrderDto>.Failure("FORBIDDEN_ROLE", "Only Owner or SalesStaff can create sales orders.");
        }

        if (string.Equals(role, WorkspaceRoles.SalesStaff, StringComparison.Ordinal))
        {
            if (!_tenantContext.UserId.HasValue)
            {
                return Result<ISalesOrderDto>.Failure("TENANT_CONTEXT_MISSING", "Authenticated user context is required.");
            }

            if (request.SalesRepId.HasValue && request.SalesRepId.Value != _tenantContext.UserId.Value)
            {
                return Result<ISalesOrderDto>.Failure("FORBIDDEN_ROLE", "SalesStaff can only create orders assigned to themselves.");
            }
        }

        var origin = string.IsNullOrWhiteSpace(request.Origin) ? OrderOrigins.BuiltInErp : request.Origin.Trim();
        if (!OrderOrigins.All.Contains(origin))
        {
            return Result<ISalesOrderDto>.Failure("INVALID_ORDER_ORIGIN", "Order origin must be BuiltInErp or ExternalSync.");
        }

        if (request.DiscountAmount < 0m)
        {
            return Result<ISalesOrderDto>.Failure("INVALID_DISCOUNT", "Discount amount cannot be negative.");
        }

        if (request.TaxAmount < 0m)
        {
            return Result<ISalesOrderDto>.Failure("INVALID_TAX", "Tax amount cannot be negative.");
        }

        if (request.Items is null || request.Items.Count == 0)
        {
            return Result<ISalesOrderDto>.Failure("EMPTY_ORDER_ITEMS", "Sales order must contain at least one item.");
        }

        foreach (var item in request.Items)
        {
            if (item is null)
            {
                return Result<ISalesOrderDto>.Failure("EMPTY_ORDER_ITEMS", "Order items cannot contain null entries.");
            }

            if (item.Qty <= 0m)
            {
                return Result<ISalesOrderDto>.Failure("INVALID_QUANTITY", "Order item quantity must be greater than zero.");
            }

            if (item.UnitPrice.HasValue && item.UnitPrice.Value < 0m)
            {
                return Result<ISalesOrderDto>.Failure("INVALID_PRICE", "Order item unit price cannot be negative.");
            }
        }

        var now = _timeProvider.GetUtcNow();
        if (!ErpServiceHelpers.TryResolveDocumentNumber(
            request.OrderNo,
            "SO",
            now,
            "INVALID_ORDER_NO",
            "Order number",
            out var orderNo,
            out var docNoError))
        {
            return Result<ISalesOrderDto>.Failure(docNoError!.Value.Code, docNoError.Value.Message);
        }

        var orderNoLower = orderNo.ToLowerInvariant();
        var orderDate = request.OrderDate ?? DateOnly.FromDateTime(now.UtcDateTime);
        var salesRepId = string.Equals(role, WorkspaceRoles.SalesStaff, StringComparison.Ordinal)
            ? _tenantContext.UserId
            : (request.SalesRepId ?? _tenantContext.UserId);

        var created = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var orderNoExists = await _db.SalesOrders
                .AnyAsync(o => o.TenantId == tenantId && o.OrderNo.ToLower() == orderNoLower, token)
                .ConfigureAwait(false);
            if (orderNoExists)
            {
                return Result<SalesOrder>.Failure("ORDER_NO_EXISTS", $"Order number '{orderNo}' already exists.");
            }

            var customer = await _db.Customers
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == request.CustomerId && c.TenantId == tenantId, token)
                .ConfigureAwait(false);
            if (customer is null)
            {
                return Result<SalesOrder>.Failure("CUSTOMER_NOT_FOUND", "Customer was not found.");
            }

            var warehouse = await ErpServiceHelpers.ResolveWarehouseAsync(_db, tenantId, request.WarehouseId, token)
                .ConfigureAwait(false);
            if (warehouse is null)
            {
                return Result<SalesOrder>.Failure("WAREHOUSE_NOT_FOUND", "Warehouse was not found.");
            }

            var productIds = request.Items.Select(i => i.ProductId).Distinct().ToList();
            var (products, productError) = await ErpServiceHelpers.LoadActiveProductsAsync(_db, tenantId, productIds, token)
                .ConfigureAwait(false);
            if (productError is not null || products is null)
            {
                return Result<SalesOrder>.Failure(productError!.Value.Code, productError.Value.Message);
            }

            var order = new SalesOrder
            {
                TenantId = tenantId,
                OrderNo = orderNo,
                CustomerId = customer.Id,
                SalesRepId = salesRepId,
                WarehouseId = warehouse.Id,
                OrderDate = orderDate,
                Origin = origin,
                Status = SalesOrderStatuses.Draft,
                DiscountAmount = ErpServiceHelpers.RoundMoney(request.DiscountAmount),
                TaxAmount = ErpServiceHelpers.RoundMoney(request.TaxAmount),
                ExternalRefId = ErpServiceHelpers.NormalizeOptional(request.ExternalRefId),
                Version = 1L,
                CreatedAt = now,
                UpdatedAt = now
            };

            foreach (var itemReq in request.Items)
            {
                var product = products[itemReq.ProductId];
                var unitPrice = ErpServiceHelpers.RoundMoney(itemReq.UnitPrice ?? product.SalePrice);
                var lineTotal = ErpServiceHelpers.RoundMoney(itemReq.Qty * unitPrice);

                order.Items.Add(new SalesOrderItem
                {
                    TenantId = tenantId,
                    SalesOrderId = order.Id,
                    ProductId = product.Id,
                    Qty = itemReq.Qty,
                    UnitPrice = unitPrice,
                    UnitCost = 0m,
                    LineTotal = lineTotal,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }

            order.Subtotal = order.Items.Sum(i => i.LineTotal);
            order.TotalAmount = order.Subtotal - order.DiscountAmount + order.TaxAmount;
            order.TotalCost = 0m;

            if (order.TotalAmount < 0m)
            {
                return Result<SalesOrder>.Failure("INVALID_DISCOUNT", "Discount cannot exceed order subtotal plus tax.");
            }

            _db.SalesOrders.Add(order);
            var saved = await ErpServiceHelpers.SaveUniqueAsync(
                _db,
                order,
                "ORDER_NO_EXISTS",
                $"Order number '{orderNo}' already exists.",
                token).ConfigureAwait(false);

            if (saved.IsSuccess && saved.Value is not null)
            {
                saved.Value.Customer = customer;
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
            return Result<ISalesOrderDto>.Failure(created.ErrorCode!, created.ErrorMessage!);
        }

        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            "SalesOrder.DraftCreated",
            "SalesOrder",
            created.Value.Id,
            new { created.Value.Id, created.Value.OrderNo, created.Value.Origin, created.Value.Status },
            now,
            ct).ConfigureAwait(false);

        return Result<ISalesOrderDto>.Success(MapOrderForRole(created.Value, role, null));
    }

    public async Task<Result<ISalesOrderDto>> ConfirmOrderAsync(Guid orderId, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<ISalesOrderDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.SalesStaff))
        {
            return Result<ISalesOrderDto>.Failure("FORBIDDEN_ROLE", "Only Owner or SalesStaff can confirm sales orders.");
        }

        var now = _timeProvider.GetUtcNow();

        var confirmed = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var order = await _db.SalesOrders
                .Include(o => o.Customer)
                .Include(o => o.Warehouse)
                .Include(o => o.Items)
                    .ThenInclude(i => i.Product)
                .FirstOrDefaultAsync(o => o.Id == orderId && o.TenantId == tenantId, token)
                .ConfigureAwait(false);

            if (order is null)
            {
                return Result<(SalesOrder Order, Guid? InvoiceId)>.Failure("ORDER_NOT_FOUND", "Sales order was not found.");
            }

            if (!CanSalesRepAccessOrder(role, order))
            {
                return Result<(SalesOrder Order, Guid? InvoiceId)>.Failure("FORBIDDEN_ROLE", "SalesStaff can only confirm their own sales orders.");
            }

            if (!string.Equals(order.Status, SalesOrderStatuses.Draft, StringComparison.Ordinal))
            {
                return Result<(SalesOrder Order, Guid? InvoiceId)>.Failure("INVALID_ORDER_STATUS", "Only Draft orders can be confirmed.");
            }

            if (order.Items.Count == 0)
            {
                return Result<(SalesOrder Order, Guid? InvoiceId)>.Failure("EMPTY_ORDER_ITEMS", "Sales order has no items.");
            }

            var distinctProductIds = order.Items.Select(i => i.ProductId).Distinct().OrderBy(id => id).ToList();
            var products = await _db.Products
                .AsNoTracking()
                .Where(p => p.TenantId == tenantId && distinctProductIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, token)
                .ConfigureAwait(false);

            foreach (var productId in distinctProductIds)
            {
                if (!products.ContainsKey(productId))
                {
                    return Result<(SalesOrder Order, Guid? InvoiceId)>.Failure("PRODUCT_NOT_FOUND", "Product was not found.");
                }
            }

            Guid? createdInvoiceId = null;

            if (string.Equals(order.Origin, OrderOrigins.BuiltInErp, StringComparison.Ordinal))
            {
                // 1. Snapshot unit_cost = product.CostPrice onto each line and recompute totals
                foreach (var item in order.Items)
                {
                    var product = products[item.ProductId];
                    item.UnitCost = product.CostPrice;
                    item.LineTotal = ErpServiceHelpers.RoundMoney(item.Qty * item.UnitPrice);
                    item.UpdatedAt = now;
                }

                order.Subtotal = order.Items.Sum(i => i.LineTotal);
                order.TotalAmount = order.Subtotal - order.DiscountAmount + order.TaxAmount;
                order.TotalCost = ErpServiceHelpers.RoundMoney(order.Items.Sum(i => i.Qty * i.UnitCost));

                // 2. Lock and validate stock in ascending ProductId order to prevent deadlocks
                var lockedBalances = new Dictionary<Guid, InventoryBalance>();
                foreach (var productId in distinctProductIds)
                {
                    var requiredQty = order.Items.Where(i => i.ProductId == productId).Sum(i => i.Qty);
                    var balance = await ErpServiceHelpers.LoadInventoryBalanceForUpdateAsync(
                        _db,
                        tenantId,
                        order.WarehouseId,
                        productId,
                        token).ConfigureAwait(false);

                    var available = balance is null ? 0m : balance.QtyOnHand - balance.QtyReserved;
                    if (balance is null || available < requiredQty)
                    {
                        var sku = products[productId].Sku;
                        return Result<(SalesOrder Order, Guid? InvoiceId)>.Failure(
                            "INSUFFICIENT_STOCK",
                            $"Insufficient available stock for product '{sku}'.");
                    }

                    lockedBalances[productId] = balance;
                }

                // 3. Deduct inventory and record OUT transactions
                foreach (var productId in distinctProductIds)
                {
                    var requiredQty = order.Items.Where(i => i.ProductId == productId).Sum(i => i.Qty);
                    var balance = lockedBalances[productId];
                    balance.QtyOnHand -= requiredQty;
                    balance.Version += 1L;
                    balance.UpdatedAt = now;
                }

                foreach (var item in order.Items)
                {
                    _db.InventoryTransactions.Add(new InventoryTransaction
                    {
                        TenantId = tenantId,
                        WarehouseId = order.WarehouseId,
                        ProductId = item.ProductId,
                        TxnType = InventoryTxnTypes.Out,
                        QtyDelta = -item.Qty,
                        UnitCost = item.UnitCost,
                        RefType = InventoryRefTypes.SalesOrder,
                        RefId = order.Id,
                        OccurredAt = now,
                        CreatedBy = _tenantContext.UserId,
                        CreatedAt = now,
                        UpdatedAt = now
                    });
                }

                // 4. Auto-create Unpaid BuiltInErp Invoice (due_date = issue_date + 15 days)
                var invoiceNo = await GenerateUniqueInvoiceNoAsync(tenantId, order.OrderNo, token).ConfigureAwait(false);
                var invoice = new Invoice
                {
                    TenantId = tenantId,
                    InvoiceNo = invoiceNo,
                    SalesOrderId = order.Id,
                    CustomerId = order.CustomerId,
                    IssueDate = order.OrderDate,
                    DueDate = order.OrderDate.AddDays(15),
                    TotalAmount = order.TotalAmount,
                    PaidAmount = 0m,
                    Status = InvoiceStatuses.Unpaid,
                    Origin = OrderOrigins.BuiltInErp,
                    Version = 1L,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                _db.Invoices.Add(invoice);
                createdInvoiceId = invoice.Id;
            }

            order.Status = SalesOrderStatuses.Confirmed;
            order.Version += 1L;
            order.UpdatedAt = now;

            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return Result<(SalesOrder Order, Guid? InvoiceId)>.Success((order, createdInvoiceId));
        }, maxAttempts: 16, retryOnUniqueViolation: false, ct).ConfigureAwait(false);

        if (confirmed.IsFailure)
        {
            return Result<ISalesOrderDto>.Failure(confirmed.ErrorCode!, confirmed.ErrorMessage!);
        }

        var confirmedOrder = confirmed.Value.Order;
        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            "SalesOrder.Confirmed",
            "SalesOrder",
            confirmedOrder.Id,
            new { confirmedOrder.Id, confirmedOrder.OrderNo, confirmedOrder.Origin, confirmed.Value.InvoiceId },
            now,
            ct).ConfigureAwait(false);

        return Result<ISalesOrderDto>.Success(MapOrderForRole(confirmedOrder, role, confirmed.Value.InvoiceId));
    }

    public async Task<Result<ISalesOrderDto>> CompleteOrderAsync(Guid orderId, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<ISalesOrderDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.WarehouseManager, WorkspaceRoles.SalesStaff))
        {
            return Result<ISalesOrderDto>.Failure("FORBIDDEN_ROLE", "Only Owner, WarehouseManager, or SalesStaff can complete orders.");
        }

        var now = _timeProvider.GetUtcNow();

        var completed = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var order = await _db.SalesOrders
                .Include(o => o.Customer)
                .Include(o => o.Warehouse)
                .Include(o => o.Items)
                    .ThenInclude(i => i.Product)
                .FirstOrDefaultAsync(o => o.Id == orderId && o.TenantId == tenantId, token)
                .ConfigureAwait(false);

            if (order is null)
            {
                return Result<(SalesOrder Order, Guid? InvoiceId)>.Failure("ORDER_NOT_FOUND", "Sales order was not found.");
            }

            if (!CanSalesRepAccessOrder(role, order))
            {
                return Result<(SalesOrder Order, Guid? InvoiceId)>.Failure("FORBIDDEN_ROLE", "SalesStaff can only complete their own sales orders.");
            }

            if (!string.Equals(order.Status, SalesOrderStatuses.Confirmed, StringComparison.Ordinal))
            {
                return Result<(SalesOrder Order, Guid? InvoiceId)>.Failure("INVALID_ORDER_STATUS", "Only Confirmed orders can be marked Completed.");
            }

            order.Status = SalesOrderStatuses.Completed;
            order.Version += 1L;
            order.UpdatedAt = now;

            await _db.SaveChangesAsync(token).ConfigureAwait(false);

            Guid? invoiceId = null;
            if (ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.Accountant))
            {
                invoiceId = await _db.Invoices
                    .AsNoTracking()
                    .Where(i => i.TenantId == tenantId && i.SalesOrderId == order.Id)
                    .OrderByDescending(i => i.CreatedAt)
                    .Select(i => (Guid?)i.Id)
                    .FirstOrDefaultAsync(token)
                    .ConfigureAwait(false);
            }

            return Result<(SalesOrder Order, Guid? InvoiceId)>.Success((order, invoiceId));
        }, maxAttempts: 8, retryOnUniqueViolation: false, ct).ConfigureAwait(false);

        if (completed.IsFailure)
        {
            return Result<ISalesOrderDto>.Failure(completed.ErrorCode!, completed.ErrorMessage!);
        }

        var completedOrder = completed.Value.Order;
        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            "SalesOrder.Completed",
            "SalesOrder",
            completedOrder.Id,
            new { completedOrder.Id, completedOrder.OrderNo, completedOrder.Status },
            now,
            ct).ConfigureAwait(false);

        return Result<ISalesOrderDto>.Success(MapOrderForRole(completedOrder, role, completed.Value.InvoiceId));
    }

    public async Task<Result<ISalesOrderDto>> CancelOrderAsync(Guid orderId, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<ISalesOrderDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.SalesStaff))
        {
            return Result<ISalesOrderDto>.Failure("FORBIDDEN_ROLE", "Only Owner or SalesStaff can cancel sales orders.");
        }

        var now = _timeProvider.GetUtcNow();

        var cancelled = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var order = await _db.SalesOrders
                .Include(o => o.Customer)
                .Include(o => o.Warehouse)
                .Include(o => o.Items)
                    .ThenInclude(i => i.Product)
                .FirstOrDefaultAsync(o => o.Id == orderId && o.TenantId == tenantId, token)
                .ConfigureAwait(false);

            if (order is null)
            {
                return Result<(SalesOrder Order, Guid? InvoiceId)>.Failure("ORDER_NOT_FOUND", "Sales order was not found.");
            }

            if (!CanSalesRepAccessOrder(role, order))
            {
                return Result<(SalesOrder Order, Guid? InvoiceId)>.Failure("FORBIDDEN_ROLE", "SalesStaff can only cancel their own sales orders.");
            }

            if (order.Status is not (SalesOrderStatuses.Draft or SalesOrderStatuses.Confirmed))
            {
                return Result<(SalesOrder Order, Guid? InvoiceId)>.Failure("INVALID_ORDER_STATUS", "Only Draft or Confirmed orders can be cancelled.");
            }

            Guid? linkedInvoiceId = null;

            if (string.Equals(order.Status, SalesOrderStatuses.Confirmed, StringComparison.Ordinal)
                && string.Equals(order.Origin, OrderOrigins.BuiltInErp, StringComparison.Ordinal))
            {
                var linkedInvoices = await _db.Invoices
                    .Where(i => i.TenantId == tenantId && i.SalesOrderId == order.Id)
                    .ToListAsync(token)
                    .ConfigureAwait(false);

                if (linkedInvoices.Any(i =>
                    i.Status is InvoiceStatuses.Paid or InvoiceStatuses.PartiallyPaid
                    || i.PaidAmount > 0m))
                {
                    return Result<(SalesOrder Order, Guid? InvoiceId)>.Failure(
                        "INVOICE_ALREADY_PAID",
                        "Cannot cancel a confirmed order whose linked invoice is already paid or partially paid.");
                }

                foreach (var invoice in linkedInvoices)
                {
                    linkedInvoiceId ??= invoice.Id;
                    if (!string.Equals(invoice.Status, InvoiceStatuses.Cancelled, StringComparison.Ordinal))
                    {
                        invoice.Status = InvoiceStatuses.Cancelled;
                        invoice.Version += 1L;
                        invoice.UpdatedAt = now;
                    }
                }

                var sortedProductIds = order.Items.Select(i => i.ProductId).Distinct().OrderBy(id => id).ToList();
                foreach (var productId in sortedProductIds)
                {
                    var restoreQty = order.Items.Where(i => i.ProductId == productId).Sum(i => i.Qty);
                    var balance = await ErpServiceHelpers.LoadInventoryBalanceForUpdateAsync(
                        _db,
                        tenantId,
                        order.WarehouseId,
                        productId,
                        token).ConfigureAwait(false);

                    if (balance is null)
                    {
                        _db.InventoryBalances.Add(new InventoryBalance
                        {
                            TenantId = tenantId,
                            WarehouseId = order.WarehouseId,
                            ProductId = productId,
                            QtyOnHand = restoreQty,
                            QtyReserved = 0m,
                            Version = 1L,
                            CreatedAt = now,
                            UpdatedAt = now
                        });
                    }
                    else
                    {
                        balance.QtyOnHand += restoreQty;
                        balance.Version += 1L;
                        balance.UpdatedAt = now;
                    }
                }

                foreach (var item in order.Items)
                {
                    _db.InventoryTransactions.Add(new InventoryTransaction
                    {
                        TenantId = tenantId,
                        WarehouseId = order.WarehouseId,
                        ProductId = item.ProductId,
                        TxnType = InventoryTxnTypes.In,
                        QtyDelta = item.Qty,
                        UnitCost = item.UnitCost,
                        RefType = InventoryRefTypes.SalesOrder,
                        RefId = order.Id,
                        OccurredAt = now,
                        CreatedBy = _tenantContext.UserId,
                        CreatedAt = now,
                        UpdatedAt = now
                    });
                }
            }

            order.Status = SalesOrderStatuses.Cancelled;
            order.Version += 1L;
            order.UpdatedAt = now;

            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return Result<(SalesOrder Order, Guid? InvoiceId)>.Success((order, linkedInvoiceId));
        }, maxAttempts: 16, retryOnUniqueViolation: true, ct).ConfigureAwait(false);

        if (cancelled.IsFailure)
        {
            return Result<ISalesOrderDto>.Failure(cancelled.ErrorCode!, cancelled.ErrorMessage!);
        }

        var cancelledOrder = cancelled.Value.Order;
        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            "SalesOrder.Cancelled",
            "SalesOrder",
            cancelledOrder.Id,
            new { cancelledOrder.Id, cancelledOrder.OrderNo, cancelledOrder.Status, cancelled.Value.InvoiceId },
            now,
            ct).ConfigureAwait(false);

        return Result<ISalesOrderDto>.Success(MapOrderForRole(cancelledOrder, role, cancelled.Value.InvoiceId));
    }

    private bool CanSalesRepAccessOrder(string role, SalesOrder order)
    {
        if (!string.Equals(role, WorkspaceRoles.SalesStaff, StringComparison.Ordinal))
        {
            return true;
        }

        return _tenantContext.UserId.HasValue && order.SalesRepId == _tenantContext.UserId.Value;
    }

    private async Task<string> GenerateUniqueInvoiceNoAsync(Guid tenantId, string orderNo, CancellationToken ct)
    {
        var basePart = orderNo.Length > 86 ? orderNo[..86] : orderNo;
        var candidate = $"INV-{basePart}";
        var candidateLower = candidate.ToLowerInvariant();

        var exists = await _db.Invoices
            .AnyAsync(i => i.TenantId == tenantId && i.InvoiceNo.ToLower() == candidateLower, ct)
            .ConfigureAwait(false);

        if (!exists)
        {
            return candidate;
        }

        return $"INV-{basePart}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";
    }

    private static ISalesOrderDto MapOrderForRole(SalesOrder order, string role, Guid? invoiceId)
    {
        if (string.Equals(role, WorkspaceRoles.WarehouseManager, StringComparison.Ordinal))
        {
            return new OrderFulfillmentDto(
                order.Id,
                order.OrderNo,
                order.CustomerId,
                order.Customer?.Name ?? string.Empty,
                order.Customer?.ShippingAddress,
                order.WarehouseId,
                order.OrderDate,
                order.Status,
                order.Items.Select(i => new OrderFulfillmentItemDto(
                    i.ProductId,
                    i.Product?.Sku ?? string.Empty,
                    i.Product?.Name ?? string.Empty,
                    i.Qty)).ToList());
        }

        if (string.Equals(role, WorkspaceRoles.SalesStaff, StringComparison.Ordinal))
        {
            return new OrderSalesRepDto(
                order.Id,
                order.TenantId,
                order.OrderNo,
                order.CustomerId,
                order.Customer?.Code ?? string.Empty,
                order.Customer?.Name ?? string.Empty,
                order.Customer?.ShippingAddress,
                order.SalesRepId,
                order.WarehouseId,
                order.Warehouse?.Code ?? string.Empty,
                order.Warehouse?.Name ?? string.Empty,
                order.OrderDate,
                order.Origin,
                order.Status,
                order.Subtotal,
                order.DiscountAmount,
                order.TaxAmount,
                order.TotalAmount,
                order.ExternalRefId,
                order.CreatedAt,
                order.UpdatedAt,
                order.Items.Select(i => new OrderItemSalesRepDto(
                    i.Id,
                    i.ProductId,
                    i.Product?.Sku ?? string.Empty,
                    i.Product?.Name ?? string.Empty,
                    i.Qty,
                    i.UnitPrice,
                    i.LineTotal)).ToList());
        }

        return new OrderFinancialDto(
            order.Id,
            order.TenantId,
            order.OrderNo,
            order.CustomerId,
            order.Customer?.Code ?? string.Empty,
            order.Customer?.Name ?? string.Empty,
            order.Customer?.ShippingAddress,
            order.SalesRepId,
            order.WarehouseId,
            order.Warehouse?.Code ?? string.Empty,
            order.Warehouse?.Name ?? string.Empty,
            order.OrderDate,
            order.Origin,
            order.Status,
            order.Subtotal,
            order.DiscountAmount,
            order.TaxAmount,
            order.TotalAmount,
            order.TotalCost,
            order.ExternalRefId,
            invoiceId,
            order.CreatedAt,
            order.UpdatedAt,
            order.Items.Select(i => new OrderItemFinancialDto(
                i.Id,
                i.ProductId,
                i.Product?.Sku ?? string.Empty,
                i.Product?.Name ?? string.Empty,
                i.Qty,
                i.UnitPrice,
                i.UnitCost,
                i.LineTotal)).ToList());
    }
}

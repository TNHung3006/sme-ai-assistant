using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.ErpCore.Contracts;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Services;

public interface ICatalogService
{
    Task<IReadOnlyList<IProductDto>> ListProductsAsync(CancellationToken ct = default);
    Task<Result<IProductDto>> GetProductByIdAsync(Guid id, CancellationToken ct = default);
    Task<Result<IProductDto>> CreateProductAsync(CreateProductRequest request, CancellationToken ct = default);
    Task<Result<IProductDto>> UpdateProductAsync(Guid id, UpdateProductRequest request, CancellationToken ct = default);
    Task<Result> DeleteProductAsync(Guid id, CancellationToken ct = default);

    Task<IReadOnlyList<WarehouseDto>> ListWarehousesAsync(CancellationToken ct = default);
    Task<Result<WarehouseDto>> GetWarehouseByIdAsync(Guid id, CancellationToken ct = default);
    Task<Result<WarehouseDto>> CreateWarehouseAsync(CreateWarehouseRequest request, CancellationToken ct = default);
    Task<Result<WarehouseDto>> UpdateWarehouseAsync(Guid id, UpdateWarehouseRequest request, CancellationToken ct = default);
    Task<Result> DeleteWarehouseAsync(Guid id, CancellationToken ct = default);

    Task<IReadOnlyList<IInventoryDto>> ListInventoryAsync(Guid? warehouseId = null, Guid? productId = null, CancellationToken ct = default);
    Task<Result<IReadOnlyList<IInventoryTransactionDto>>> ListInventoryTransactionsAsync(Guid? warehouseId = null, Guid? productId = null, CancellationToken ct = default);
    Task<Result<InventoryBalanceDto>> AdjustInventoryAsync(AdjustInventoryRequest request, CancellationToken ct = default);

    Task<IReadOnlyList<ICustomerDto>> ListCustomersAsync(CancellationToken ct = default);
    Task<Result<ICustomerDto>> GetCustomerByIdAsync(Guid id, CancellationToken ct = default);
    Task<Result<CustomerDto>> CreateCustomerAsync(CreateCustomerRequest request, CancellationToken ct = default);
    Task<Result<CustomerDto>> UpdateCustomerAsync(Guid id, UpdateCustomerRequest request, CancellationToken ct = default);
    Task<Result> DeleteCustomerAsync(Guid id, CancellationToken ct = default);

    Task<Result<IReadOnlyList<SupplierDto>>> ListSuppliersAsync(CancellationToken ct = default);
    Task<Result<SupplierDto>> GetSupplierByIdAsync(Guid id, CancellationToken ct = default);
    Task<Result<SupplierDto>> CreateSupplierAsync(CreateSupplierRequest request, CancellationToken ct = default);
    Task<Result<SupplierDto>> UpdateSupplierAsync(Guid id, UpdateSupplierRequest request, CancellationToken ct = default);
    Task<Result> DeleteSupplierAsync(Guid id, CancellationToken ct = default);
}

public sealed class CatalogService : ICatalogService
{
    private readonly ErpDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly TimeProvider _timeProvider;
    private readonly IAuditWriter _auditWriter;

    public CatalogService(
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

    public async Task<IReadOnlyList<IProductDto>> ListProductsAsync(CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Array.Empty<IProductDto>();
        }

        var products = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.Products
                .AsNoTracking()
                .Where(p => p.TenantId == tenantId)
                .OrderBy(p => p.Sku)
                .ToListAsync(token), ct).ConfigureAwait(false);

        return products.Select(p => MapProductForRole(p, role)).ToList();
    }

    public async Task<Result<IProductDto>> GetProductByIdAsync(Guid id, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<IProductDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        var product = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.Products
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == id && p.TenantId == tenantId, token), ct).ConfigureAwait(false);

        return product is null
            ? Result<IProductDto>.Failure("PRODUCT_NOT_FOUND", "Product was not found.")
            : Result<IProductDto>.Success(MapProductForRole(product, role));
    }

    public async Task<Result<IProductDto>> CreateProductAsync(CreateProductRequest request, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<IProductDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.WarehouseManager))
        {
            return Result<IProductDto>.Failure("FORBIDDEN_ROLE", "Only Owner or WarehouseManager can create products.");
        }

        var validationError = ValidateProductFields(
            request.Sku,
            request.Name,
            request.Unit,
            request.CostPrice,
            request.SalePrice,
            request.ReorderPoint,
            request.LeadTimeDays,
            role);
        if (validationError is not null)
        {
            return Result<IProductDto>.Failure(validationError.Value.Code, validationError.Value.Message);
        }

        var sku = request.Sku.Trim();
        var skuLower = sku.ToLowerInvariant();
        var now = _timeProvider.GetUtcNow();

        var created = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var skuExists = await _db.Products
                .AnyAsync(p => p.TenantId == tenantId && p.Sku.ToLower() == skuLower, token)
                .ConfigureAwait(false);
            if (skuExists)
            {
                return Result<Product>.Failure("PRODUCT_SKU_EXISTS", $"Product SKU '{sku}' already exists.");
            }

            var product = new Product
            {
                TenantId = tenantId,
                Sku = sku,
                Name = request.Name.Trim(),
                Category = ErpServiceHelpers.NormalizeOptional(request.Category),
                Unit = request.Unit.Trim(),
                CostPrice = string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal)
                    ? (request.CostPrice ?? 0m)
                    : 0m,
                SalePrice = request.SalePrice,
                ReorderPoint = request.ReorderPoint,
                LeadTimeDays = request.LeadTimeDays,
                IsActive = request.IsActive,
                ExternalRefId = ErpServiceHelpers.NormalizeOptional(request.ExternalRefId),
                CreatedAt = now,
                UpdatedAt = now
            };

            _db.Products.Add(product);
            return await ErpServiceHelpers.SaveUniqueAsync(
                _db,
                product,
                "PRODUCT_SKU_EXISTS",
                $"Product SKU '{sku}' already exists.",
                token).ConfigureAwait(false);
        }, maxAttempts: 5, retryOnUniqueViolation: false, ct).ConfigureAwait(false);

        if (created.IsFailure || created.Value is null)
        {
            return Result<IProductDto>.Failure(created.ErrorCode!, created.ErrorMessage!);
        }

        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            "Product.Created",
            "Product",
            created.Value.Id,
            new { created.Value.Id, created.Value.Sku, created.Value.Name, created.Value.IsActive },
            now,
            ct).ConfigureAwait(false);

        return Result<IProductDto>.Success(MapProductForRole(created.Value, role));
    }

    public async Task<Result<IProductDto>> UpdateProductAsync(Guid id, UpdateProductRequest request, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<IProductDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.WarehouseManager))
        {
            return Result<IProductDto>.Failure("FORBIDDEN_ROLE", "Only Owner or WarehouseManager can update products.");
        }

        var validationError = ValidateProductFields(
            request.Sku,
            request.Name,
            request.Unit,
            request.CostPrice,
            request.SalePrice,
            request.ReorderPoint,
            request.LeadTimeDays,
            role);
        if (validationError is not null)
        {
            return Result<IProductDto>.Failure(validationError.Value.Code, validationError.Value.Message);
        }

        var sku = request.Sku.Trim();
        var skuLower = sku.ToLowerInvariant();
        var now = _timeProvider.GetUtcNow();

        var updated = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var product = await _db.Products
                .FirstOrDefaultAsync(p => p.Id == id && p.TenantId == tenantId, token)
                .ConfigureAwait(false);
            if (product is null)
            {
                return Result<Product>.Failure("PRODUCT_NOT_FOUND", "Product was not found.");
            }

            var skuTaken = await _db.Products
                .AnyAsync(p => p.TenantId == tenantId && p.Id != id && p.Sku.ToLower() == skuLower, token)
                .ConfigureAwait(false);
            if (skuTaken)
            {
                return Result<Product>.Failure("PRODUCT_SKU_EXISTS", $"Product SKU '{sku}' already exists.");
            }

            product.Sku = sku;
            product.Name = request.Name.Trim();
            product.Category = ErpServiceHelpers.NormalizeOptional(request.Category);
            product.Unit = request.Unit.Trim();
            if (string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal) && request.CostPrice.HasValue)
            {
                product.CostPrice = request.CostPrice.Value;
            }

            product.SalePrice = request.SalePrice;
            product.ReorderPoint = request.ReorderPoint;
            product.LeadTimeDays = request.LeadTimeDays;
            product.IsActive = request.IsActive;
            product.ExternalRefId = ErpServiceHelpers.NormalizeOptional(request.ExternalRefId);
            product.UpdatedAt = now;

            return await ErpServiceHelpers.SaveUniqueAsync(
                _db,
                product,
                "PRODUCT_SKU_EXISTS",
                $"Product SKU '{sku}' already exists.",
                token).ConfigureAwait(false);
        }, maxAttempts: 5, retryOnUniqueViolation: false, ct).ConfigureAwait(false);

        if (updated.IsFailure || updated.Value is null)
        {
            return Result<IProductDto>.Failure(updated.ErrorCode!, updated.ErrorMessage!);
        }

        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            "Product.Updated",
            "Product",
            updated.Value.Id,
            new { updated.Value.Id, updated.Value.Sku, updated.Value.Name, updated.Value.IsActive },
            now,
            ct).ConfigureAwait(false);

        return Result<IProductDto>.Success(MapProductForRole(updated.Value, role));
    }

    public async Task<Result> DeleteProductAsync(Guid id, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal))
        {
            return Result.Failure("FORBIDDEN_ROLE", "Only Owner can delete products.");
        }

        var now = _timeProvider.GetUtcNow();
        var deleteResult = await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var product = await _db.Products
                .FirstOrDefaultAsync(p => p.Id == id && p.TenantId == tenantId, token)
                .ConfigureAwait(false);
            if (product is null)
            {
                return Result.Failure("PRODUCT_NOT_FOUND", "Product was not found.");
            }

            var hasBalances = await _db.InventoryBalances
                .AnyAsync(b => b.TenantId == tenantId && b.ProductId == id, token)
                .ConfigureAwait(false);
            var hasTxns = await _db.InventoryTransactions
                .AnyAsync(t => t.TenantId == tenantId && t.ProductId == id, token)
                .ConfigureAwait(false);
            if (hasBalances || hasTxns)
            {
                return Result.Failure("PRODUCT_IN_USE", "Cannot delete a product with inventory history.");
            }

            _db.Products.Remove(product);
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return Result.Success();
        }, ct).ConfigureAwait(false);

        if (deleteResult.IsSuccess)
        {
            await ErpServiceHelpers.WriteAuditAsync(
                _auditWriter,
                tenantId,
                _tenantContext.UserId,
                "Product.Deleted",
                "Product",
                id,
                null,
                now,
                ct).ConfigureAwait(false);
        }

        return deleteResult;
    }

    public async Task<IReadOnlyList<WarehouseDto>> ListWarehousesAsync(CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out _))
        {
            return Array.Empty<WarehouseDto>();
        }

        var warehouses = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.Warehouses
                .AsNoTracking()
                .Where(w => w.TenantId == tenantId)
                .OrderByDescending(w => w.IsDefault)
                .ThenBy(w => w.Code)
                .ToListAsync(token), ct).ConfigureAwait(false);

        return warehouses.Select(MapWarehouse).ToList();
    }

    public async Task<Result<WarehouseDto>> GetWarehouseByIdAsync(Guid id, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out _))
        {
            return Result<WarehouseDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        var warehouse = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.Warehouses
                .AsNoTracking()
                .FirstOrDefaultAsync(w => w.Id == id && w.TenantId == tenantId, token), ct).ConfigureAwait(false);

        return warehouse is null
            ? Result<WarehouseDto>.Failure("WAREHOUSE_NOT_FOUND", "Warehouse was not found.")
            : Result<WarehouseDto>.Success(MapWarehouse(warehouse));
    }

    public async Task<Result<WarehouseDto>> CreateWarehouseAsync(CreateWarehouseRequest request, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<WarehouseDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.WarehouseManager))
        {
            return Result<WarehouseDto>.Failure("FORBIDDEN_ROLE", "Only Owner or WarehouseManager can create warehouses.");
        }

        var validationError = ValidateCodeAndName(request.Code, request.Name, "Warehouse");
        if (validationError is not null)
        {
            return Result<WarehouseDto>.Failure(validationError.Value.Code, validationError.Value.Message);
        }

        var code = request.Code.Trim();
        var codeLower = code.ToLowerInvariant();
        var now = _timeProvider.GetUtcNow();

        var created = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var codeExists = await _db.Warehouses
                .AnyAsync(w => w.TenantId == tenantId && w.Code.ToLower() == codeLower, token)
                .ConfigureAwait(false);
            if (codeExists)
            {
                return Result<Warehouse>.Failure("WAREHOUSE_CODE_EXISTS", $"Warehouse code '{code}' already exists.");
            }

            if (request.IsDefault)
            {
                await ClearExistingDefaultWarehouseAsync(tenantId, null, now, token).ConfigureAwait(false);
            }

            var warehouse = new Warehouse
            {
                TenantId = tenantId,
                Code = code,
                Name = request.Name.Trim(),
                Address = ErpServiceHelpers.NormalizeOptional(request.Address),
                IsDefault = request.IsDefault,
                CreatedAt = now,
                UpdatedAt = now
            };

            _db.Warehouses.Add(warehouse);
            return await ErpServiceHelpers.SaveUniqueAsync(
                _db,
                warehouse,
                "WAREHOUSE_CODE_EXISTS",
                $"Warehouse code '{code}' already exists.",
                token).ConfigureAwait(false);
        }, maxAttempts: 5, retryOnUniqueViolation: false, ct).ConfigureAwait(false);

        if (created.IsFailure || created.Value is null)
        {
            return Result<WarehouseDto>.Failure(created.ErrorCode!, created.ErrorMessage!);
        }

        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            "Warehouse.Created",
            "Warehouse",
            created.Value.Id,
            new { created.Value.Id, created.Value.Code, created.Value.Name, created.Value.IsDefault },
            now,
            ct).ConfigureAwait(false);

        return Result<WarehouseDto>.Success(MapWarehouse(created.Value));
    }

    public async Task<Result<WarehouseDto>> UpdateWarehouseAsync(Guid id, UpdateWarehouseRequest request, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<WarehouseDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.WarehouseManager))
        {
            return Result<WarehouseDto>.Failure("FORBIDDEN_ROLE", "Only Owner or WarehouseManager can update warehouses.");
        }

        var validationError = ValidateCodeAndName(request.Code, request.Name, "Warehouse");
        if (validationError is not null)
        {
            return Result<WarehouseDto>.Failure(validationError.Value.Code, validationError.Value.Message);
        }

        var code = request.Code.Trim();
        var codeLower = code.ToLowerInvariant();
        var now = _timeProvider.GetUtcNow();

        var updated = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var warehouse = await _db.Warehouses
                .FirstOrDefaultAsync(w => w.Id == id && w.TenantId == tenantId, token)
                .ConfigureAwait(false);
            if (warehouse is null)
            {
                return Result<Warehouse>.Failure("WAREHOUSE_NOT_FOUND", "Warehouse was not found.");
            }

            var codeTaken = await _db.Warehouses
                .AnyAsync(w => w.TenantId == tenantId && w.Id != id && w.Code.ToLower() == codeLower, token)
                .ConfigureAwait(false);
            if (codeTaken)
            {
                return Result<Warehouse>.Failure("WAREHOUSE_CODE_EXISTS", $"Warehouse code '{code}' already exists.");
            }

            if (request.IsDefault)
            {
                await ClearExistingDefaultWarehouseAsync(tenantId, id, now, token).ConfigureAwait(false);
            }

            warehouse.Code = code;
            warehouse.Name = request.Name.Trim();
            warehouse.Address = ErpServiceHelpers.NormalizeOptional(request.Address);
            warehouse.IsDefault = request.IsDefault;
            warehouse.UpdatedAt = now;

            return await ErpServiceHelpers.SaveUniqueAsync(
                _db,
                warehouse,
                "WAREHOUSE_CODE_EXISTS",
                $"Warehouse code '{code}' already exists.",
                token).ConfigureAwait(false);
        }, maxAttempts: 5, retryOnUniqueViolation: false, ct).ConfigureAwait(false);

        if (updated.IsFailure || updated.Value is null)
        {
            return Result<WarehouseDto>.Failure(updated.ErrorCode!, updated.ErrorMessage!);
        }

        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            "Warehouse.Updated",
            "Warehouse",
            updated.Value.Id,
            new { updated.Value.Id, updated.Value.Code, updated.Value.Name, updated.Value.IsDefault },
            now,
            ct).ConfigureAwait(false);

        return Result<WarehouseDto>.Success(MapWarehouse(updated.Value));
    }

    public async Task<Result> DeleteWarehouseAsync(Guid id, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal))
        {
            return Result.Failure("FORBIDDEN_ROLE", "Only Owner can delete warehouses.");
        }

        var now = _timeProvider.GetUtcNow();
        var result = await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var warehouse = await _db.Warehouses
                .FirstOrDefaultAsync(w => w.Id == id && w.TenantId == tenantId, token)
                .ConfigureAwait(false);
            if (warehouse is null)
            {
                return Result.Failure("WAREHOUSE_NOT_FOUND", "Warehouse was not found.");
            }

            if (warehouse.IsDefault)
            {
                return Result.Failure("DEFAULT_WAREHOUSE_PROTECTED", "Cannot delete the default warehouse.");
            }

            var hasBalances = await _db.InventoryBalances
                .AnyAsync(b => b.TenantId == tenantId && b.WarehouseId == id, token)
                .ConfigureAwait(false);
            var hasTxns = await _db.InventoryTransactions
                .AnyAsync(t => t.TenantId == tenantId && t.WarehouseId == id, token)
                .ConfigureAwait(false);
            if (hasBalances || hasTxns)
            {
                return Result.Failure("WAREHOUSE_IN_USE", "Cannot delete a warehouse with inventory history.");
            }

            _db.Warehouses.Remove(warehouse);
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return Result.Success();
        }, ct).ConfigureAwait(false);

        if (result.IsSuccess)
        {
            await ErpServiceHelpers.WriteAuditAsync(
                _auditWriter,
                tenantId,
                _tenantContext.UserId,
                "Warehouse.Deleted",
                "Warehouse",
                id,
                null,
                now,
                ct).ConfigureAwait(false);
        }

        return result;
    }

    public async Task<IReadOnlyList<IInventoryDto>> ListInventoryAsync(
        Guid? warehouseId = null,
        Guid? productId = null,
        CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Array.Empty<IInventoryDto>();
        }

        var rows = await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var query = _db.InventoryBalances
                .AsNoTracking()
                .Include(b => b.Warehouse)
                .Include(b => b.Product)
                .Where(b => b.TenantId == tenantId);

            if (warehouseId.HasValue)
            {
                query = query.Where(b => b.WarehouseId == warehouseId.Value);
            }

            if (productId.HasValue)
            {
                query = query.Where(b => b.ProductId == productId.Value);
            }

            return await query
                .OrderBy(b => b.Warehouse!.Code)
                .ThenBy(b => b.Product!.Sku)
                .ToListAsync(token)
                .ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        var isSales = string.Equals(role, WorkspaceRoles.SalesStaff, StringComparison.Ordinal);
        return rows.Select(b => MapInventoryForRole(b, isSales)).ToList();
    }

    public async Task<Result<IReadOnlyList<IInventoryTransactionDto>>> ListInventoryTransactionsAsync(
        Guid? warehouseId = null,
        Guid? productId = null,
        CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<IReadOnlyList<IInventoryTransactionDto>>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.Accountant, WorkspaceRoles.WarehouseManager))
        {
            return Result<IReadOnlyList<IInventoryTransactionDto>>.Failure("FORBIDDEN_ROLE", "SalesStaff cannot access raw inventory transaction logs.");
        }

        var txns = await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var query = _db.InventoryTransactions
                .AsNoTracking()
                .Include(t => t.Warehouse)
                .Include(t => t.Product)
                .Where(t => t.TenantId == tenantId);

            if (warehouseId.HasValue)
            {
                query = query.Where(t => t.WarehouseId == warehouseId.Value);
            }

            if (productId.HasValue)
            {
                query = query.Where(t => t.ProductId == productId.Value);
            }

            return await query
                .OrderByDescending(t => t.OccurredAt)
                .ToListAsync(token)
                .ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        var canViewFinancials = CanViewFinancials(role);
        IReadOnlyList<IInventoryTransactionDto> mapped = txns
            .Select(t => MapTransactionForRole(t, canViewFinancials))
            .ToList();

        return Result<IReadOnlyList<IInventoryTransactionDto>>.Success(mapped);
    }

    public async Task<Result<InventoryBalanceDto>> AdjustInventoryAsync(AdjustInventoryRequest request, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<InventoryBalanceDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.WarehouseManager))
        {
            return Result<InventoryBalanceDto>.Failure("FORBIDDEN_ROLE", "Only Owner or WarehouseManager can adjust inventory.");
        }

        if (request.QtyDelta == 0m)
        {
            return Result<InventoryBalanceDto>.Failure("INVALID_QUANTITY", "Quantity delta must be non-zero.");
        }

        if (!string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal) && request.UnitCost.HasValue)
        {
            return Result<InventoryBalanceDto>.Failure("UNIT_COST_FORBIDDEN", "Only Owner can specify unit cost on manual adjustments.");
        }

        if (request.UnitCost.HasValue && request.UnitCost.Value < 0m)
        {
            return Result<InventoryBalanceDto>.Failure("INVALID_PRICE", "Unit cost cannot be negative.");
        }

        var now = _timeProvider.GetUtcNow();

        var adjusted = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var warehouse = await _db.Warehouses
                .AsNoTracking()
                .FirstOrDefaultAsync(w => w.Id == request.WarehouseId && w.TenantId == tenantId, token)
                .ConfigureAwait(false);
            if (warehouse is null)
            {
                return Result<InventoryBalanceDto>.Failure("WAREHOUSE_NOT_FOUND", "Warehouse was not found.");
            }

            var product = await _db.Products
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == request.ProductId && p.TenantId == tenantId, token)
                .ConfigureAwait(false);
            if (product is null)
            {
                return Result<InventoryBalanceDto>.Failure("PRODUCT_NOT_FOUND", "Product was not found.");
            }

            var balance = await LoadInventoryBalanceForUpdateAsync(tenantId, warehouse.Id, product.Id, token)
                .ConfigureAwait(false);

            var currentOnHand = balance?.QtyOnHand ?? 0m;
            var currentReserved = balance?.QtyReserved ?? 0m;
            var newOnHand = currentOnHand + request.QtyDelta;

            if (newOnHand < 0m || newOnHand < currentReserved)
            {
                return Result<InventoryBalanceDto>.Failure(
                    "INSUFFICIENT_STOCK",
                    "Adjustment would result in negative or below-reserved stock.");
            }

            if (balance is null)
            {
                balance = new InventoryBalance
                {
                    TenantId = tenantId,
                    WarehouseId = warehouse.Id,
                    ProductId = product.Id,
                    QtyOnHand = newOnHand,
                    QtyReserved = 0m,
                    Version = 1L,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                _db.InventoryBalances.Add(balance);
            }
            else
            {
                balance.QtyOnHand = newOnHand;
                balance.Version += 1L;
                balance.UpdatedAt = now;
            }

            var txn = new InventoryTransaction
            {
                TenantId = tenantId,
                WarehouseId = warehouse.Id,
                ProductId = product.Id,
                TxnType = InventoryTxnTypes.Adjust,
                QtyDelta = request.QtyDelta,
                UnitCost = request.UnitCost ?? product.CostPrice,
                RefType = InventoryRefTypes.ManualAdjust,
                RefId = request.RefId,
                OccurredAt = now,
                CreatedBy = _tenantContext.UserId,
                CreatedAt = now,
                UpdatedAt = now
            };
            _db.InventoryTransactions.Add(txn);

            await _db.SaveChangesAsync(token).ConfigureAwait(false);

            return Result<InventoryBalanceDto>.Success(new InventoryBalanceDto(
                balance.Id,
                balance.TenantId,
                warehouse.Id,
                warehouse.Code,
                warehouse.Name,
                product.Id,
                product.Sku,
                product.Name,
                balance.QtyOnHand,
                balance.QtyReserved,
                balance.QtyAvailable,
                balance.UpdatedAt));
        }, maxAttempts: 12, retryOnUniqueViolation: true, ct).ConfigureAwait(false);

        if (adjusted.IsSuccess && adjusted.Value is not null)
        {
            await ErpServiceHelpers.WriteAuditAsync(
                _auditWriter,
                tenantId,
                _tenantContext.UserId,
                "Inventory.Adjusted",
                "InventoryBalance",
                adjusted.Value.Id,
                new { adjusted.Value.WarehouseId, adjusted.Value.ProductId, request.QtyDelta, adjusted.Value.QtyOnHand },
                now,
                ct).ConfigureAwait(false);
        }

        return adjusted;
    }

    public async Task<IReadOnlyList<ICustomerDto>> ListCustomersAsync(CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Array.Empty<ICustomerDto>();
        }

        var customers = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.Customers
                .AsNoTracking()
                .Where(c => c.TenantId == tenantId)
                .OrderBy(c => c.Code)
                .ToListAsync(token), ct).ConfigureAwait(false);

        return customers.Select(c => MapCustomerForRole(c, role)).ToList();
    }

    public async Task<Result<ICustomerDto>> GetCustomerByIdAsync(Guid id, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<ICustomerDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        var customer = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.Customers
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == id && c.TenantId == tenantId, token), ct).ConfigureAwait(false);

        return customer is null
            ? Result<ICustomerDto>.Failure("CUSTOMER_NOT_FOUND", "Customer was not found.")
            : Result<ICustomerDto>.Success(MapCustomerForRole(customer, role));
    }

    public async Task<Result<CustomerDto>> CreateCustomerAsync(CreateCustomerRequest request, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<CustomerDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.SalesStaff))
        {
            return Result<CustomerDto>.Failure("FORBIDDEN_ROLE", "Only Owner or SalesStaff can create customers.");
        }

        var validationError = ValidateCodeAndName(request.Code, request.Name, "Customer");
        if (validationError is not null)
        {
            return Result<CustomerDto>.Failure(validationError.Value.Code, validationError.Value.Message);
        }

        var code = request.Code.Trim();
        var codeLower = code.ToLowerInvariant();
        var now = _timeProvider.GetUtcNow();

        var created = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var exists = await _db.Customers
                .AnyAsync(c => c.TenantId == tenantId && c.Code.ToLower() == codeLower, token)
                .ConfigureAwait(false);
            if (exists)
            {
                return Result<Customer>.Failure("CUSTOMER_CODE_EXISTS", $"Customer code '{code}' already exists.");
            }

            var customer = new Customer
            {
                TenantId = tenantId,
                Code = code,
                Name = request.Name.Trim(),
                Email = ErpServiceHelpers.NormalizeOptional(request.Email),
                Phone = ErpServiceHelpers.NormalizeOptional(request.Phone),
                ShippingAddress = ErpServiceHelpers.NormalizeOptional(request.ShippingAddress),
                Segment = ErpServiceHelpers.NormalizeOptional(request.Segment),
                ExternalRefId = ErpServiceHelpers.NormalizeOptional(request.ExternalRefId),
                CreatedAt = now,
                UpdatedAt = now
            };

            _db.Customers.Add(customer);
            return await ErpServiceHelpers.SaveUniqueAsync(
                _db,
                customer,
                "CUSTOMER_CODE_EXISTS",
                $"Customer code '{code}' already exists.",
                token).ConfigureAwait(false);
        }, maxAttempts: 5, retryOnUniqueViolation: false, ct).ConfigureAwait(false);

        if (created.IsFailure || created.Value is null)
        {
            return Result<CustomerDto>.Failure(created.ErrorCode!, created.ErrorMessage!);
        }

        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            "Customer.Created",
            "Customer",
            created.Value.Id,
            new { created.Value.Id, created.Value.Code, created.Value.Name },
            now,
            ct).ConfigureAwait(false);

        return Result<CustomerDto>.Success(MapCustomerFull(created.Value));
    }

    public async Task<Result<CustomerDto>> UpdateCustomerAsync(Guid id, UpdateCustomerRequest request, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<CustomerDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal))
        {
            return Result<CustomerDto>.Failure("FORBIDDEN_ROLE", "Only Owner can update customers.");
        }

        var validationError = ValidateCodeAndName(request.Code, request.Name, "Customer");
        if (validationError is not null)
        {
            return Result<CustomerDto>.Failure(validationError.Value.Code, validationError.Value.Message);
        }

        var code = request.Code.Trim();
        var codeLower = code.ToLowerInvariant();
        var now = _timeProvider.GetUtcNow();

        var updated = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var customer = await _db.Customers
                .FirstOrDefaultAsync(c => c.Id == id && c.TenantId == tenantId, token)
                .ConfigureAwait(false);
            if (customer is null)
            {
                return Result<Customer>.Failure("CUSTOMER_NOT_FOUND", "Customer was not found.");
            }

            var codeTaken = await _db.Customers
                .AnyAsync(c => c.TenantId == tenantId && c.Id != id && c.Code.ToLower() == codeLower, token)
                .ConfigureAwait(false);
            if (codeTaken)
            {
                return Result<Customer>.Failure("CUSTOMER_CODE_EXISTS", $"Customer code '{code}' already exists.");
            }

            customer.Code = code;
            customer.Name = request.Name.Trim();
            customer.Email = ErpServiceHelpers.NormalizeOptional(request.Email);
            customer.Phone = ErpServiceHelpers.NormalizeOptional(request.Phone);
            customer.ShippingAddress = ErpServiceHelpers.NormalizeOptional(request.ShippingAddress);
            customer.Segment = ErpServiceHelpers.NormalizeOptional(request.Segment);
            customer.ExternalRefId = ErpServiceHelpers.NormalizeOptional(request.ExternalRefId);
            customer.UpdatedAt = now;

            return await ErpServiceHelpers.SaveUniqueAsync(
                _db,
                customer,
                "CUSTOMER_CODE_EXISTS",
                $"Customer code '{code}' already exists.",
                token).ConfigureAwait(false);
        }, maxAttempts: 5, retryOnUniqueViolation: false, ct).ConfigureAwait(false);

        if (updated.IsFailure || updated.Value is null)
        {
            return Result<CustomerDto>.Failure(updated.ErrorCode!, updated.ErrorMessage!);
        }

        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            "Customer.Updated",
            "Customer",
            updated.Value.Id,
            new { updated.Value.Id, updated.Value.Code, updated.Value.Name },
            now,
            ct).ConfigureAwait(false);

        return Result<CustomerDto>.Success(MapCustomerFull(updated.Value));
    }

    public async Task<Result> DeleteCustomerAsync(Guid id, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal))
        {
            return Result.Failure("FORBIDDEN_ROLE", "Only Owner can delete customers.");
        }

        var now = _timeProvider.GetUtcNow();
        var result = await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var customer = await _db.Customers
                .FirstOrDefaultAsync(c => c.Id == id && c.TenantId == tenantId, token)
                .ConfigureAwait(false);
            if (customer is null)
            {
                return Result.Failure("CUSTOMER_NOT_FOUND", "Customer was not found.");
            }

            _db.Customers.Remove(customer);
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return Result.Success();
        }, ct).ConfigureAwait(false);

        if (result.IsSuccess)
        {
            await ErpServiceHelpers.WriteAuditAsync(
                _auditWriter,
                tenantId,
                _tenantContext.UserId,
                "Customer.Deleted",
                "Customer",
                id,
                null,
                now,
                ct).ConfigureAwait(false);
        }

        return result;
    }

    public async Task<Result<IReadOnlyList<SupplierDto>>> ListSuppliersAsync(CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<IReadOnlyList<SupplierDto>>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.Accountant, WorkspaceRoles.WarehouseManager))
        {
            return Result<IReadOnlyList<SupplierDto>>.Failure("FORBIDDEN_ROLE", "SalesStaff cannot access suppliers.");
        }

        var suppliers = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.Suppliers
                .AsNoTracking()
                .Where(s => s.TenantId == tenantId)
                .OrderBy(s => s.Code)
                .ToListAsync(token), ct).ConfigureAwait(false);

        IReadOnlyList<SupplierDto> mapped = suppliers.Select(MapSupplier).ToList();
        return Result<IReadOnlyList<SupplierDto>>.Success(mapped);
    }

    public async Task<Result<SupplierDto>> GetSupplierByIdAsync(Guid id, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<SupplierDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.Accountant, WorkspaceRoles.WarehouseManager))
        {
            return Result<SupplierDto>.Failure("FORBIDDEN_ROLE", "SalesStaff cannot access suppliers.");
        }

        var supplier = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.Suppliers
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId, token), ct).ConfigureAwait(false);

        return supplier is null
            ? Result<SupplierDto>.Failure("SUPPLIER_NOT_FOUND", "Supplier was not found.")
            : Result<SupplierDto>.Success(MapSupplier(supplier));
    }

    public async Task<Result<SupplierDto>> CreateSupplierAsync(CreateSupplierRequest request, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<SupplierDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.WarehouseManager))
        {
            return Result<SupplierDto>.Failure("FORBIDDEN_ROLE", "Only Owner or WarehouseManager can create suppliers.");
        }

        var validationError = ValidateSupplierFields(request.Code, request.Name, request.PaymentTermsDays);
        if (validationError is not null)
        {
            return Result<SupplierDto>.Failure(validationError.Value.Code, validationError.Value.Message);
        }

        var code = request.Code.Trim();
        var codeLower = code.ToLowerInvariant();
        var now = _timeProvider.GetUtcNow();

        var created = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var exists = await _db.Suppliers
                .AnyAsync(s => s.TenantId == tenantId && s.Code.ToLower() == codeLower, token)
                .ConfigureAwait(false);
            if (exists)
            {
                return Result<Supplier>.Failure("SUPPLIER_CODE_EXISTS", $"Supplier code '{code}' already exists.");
            }

            var supplier = new Supplier
            {
                TenantId = tenantId,
                Code = code,
                Name = request.Name.Trim(),
                Email = ErpServiceHelpers.NormalizeOptional(request.Email),
                Phone = ErpServiceHelpers.NormalizeOptional(request.Phone),
                PaymentTermsDays = request.PaymentTermsDays,
                ExternalRefId = ErpServiceHelpers.NormalizeOptional(request.ExternalRefId),
                CreatedAt = now,
                UpdatedAt = now
            };

            _db.Suppliers.Add(supplier);
            return await ErpServiceHelpers.SaveUniqueAsync(
                _db,
                supplier,
                "SUPPLIER_CODE_EXISTS",
                $"Supplier code '{code}' already exists.",
                token).ConfigureAwait(false);
        }, maxAttempts: 5, retryOnUniqueViolation: false, ct).ConfigureAwait(false);

        if (created.IsFailure || created.Value is null)
        {
            return Result<SupplierDto>.Failure(created.ErrorCode!, created.ErrorMessage!);
        }

        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            "Supplier.Created",
            "Supplier",
            created.Value.Id,
            new { created.Value.Id, created.Value.Code, created.Value.Name },
            now,
            ct).ConfigureAwait(false);

        return Result<SupplierDto>.Success(MapSupplier(created.Value));
    }

    public async Task<Result<SupplierDto>> UpdateSupplierAsync(Guid id, UpdateSupplierRequest request, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<SupplierDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.WarehouseManager))
        {
            return Result<SupplierDto>.Failure("FORBIDDEN_ROLE", "Only Owner or WarehouseManager can update suppliers.");
        }

        var validationError = ValidateSupplierFields(request.Code, request.Name, request.PaymentTermsDays);
        if (validationError is not null)
        {
            return Result<SupplierDto>.Failure(validationError.Value.Code, validationError.Value.Message);
        }

        var code = request.Code.Trim();
        var codeLower = code.ToLowerInvariant();
        var now = _timeProvider.GetUtcNow();

        var updated = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var supplier = await _db.Suppliers
                .FirstOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId, token)
                .ConfigureAwait(false);
            if (supplier is null)
            {
                return Result<Supplier>.Failure("SUPPLIER_NOT_FOUND", "Supplier was not found.");
            }

            var codeTaken = await _db.Suppliers
                .AnyAsync(s => s.TenantId == tenantId && s.Id != id && s.Code.ToLower() == codeLower, token)
                .ConfigureAwait(false);
            if (codeTaken)
            {
                return Result<Supplier>.Failure("SUPPLIER_CODE_EXISTS", $"Supplier code '{code}' already exists.");
            }

            supplier.Code = code;
            supplier.Name = request.Name.Trim();
            supplier.Email = ErpServiceHelpers.NormalizeOptional(request.Email);
            supplier.Phone = ErpServiceHelpers.NormalizeOptional(request.Phone);
            supplier.PaymentTermsDays = request.PaymentTermsDays;
            supplier.ExternalRefId = ErpServiceHelpers.NormalizeOptional(request.ExternalRefId);
            supplier.UpdatedAt = now;

            return await ErpServiceHelpers.SaveUniqueAsync(
                _db,
                supplier,
                "SUPPLIER_CODE_EXISTS",
                $"Supplier code '{code}' already exists.",
                token).ConfigureAwait(false);
        }, maxAttempts: 5, retryOnUniqueViolation: false, ct).ConfigureAwait(false);

        if (updated.IsFailure || updated.Value is null)
        {
            return Result<SupplierDto>.Failure(updated.ErrorCode!, updated.ErrorMessage!);
        }

        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            "Supplier.Updated",
            "Supplier",
            updated.Value.Id,
            new { updated.Value.Id, updated.Value.Code, updated.Value.Name },
            now,
            ct).ConfigureAwait(false);

        return Result<SupplierDto>.Success(MapSupplier(updated.Value));
    }

    public async Task<Result> DeleteSupplierAsync(Guid id, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.WarehouseManager))
        {
            return Result.Failure("FORBIDDEN_ROLE", "Only Owner or WarehouseManager can delete suppliers.");
        }

        var now = _timeProvider.GetUtcNow();
        var result = await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var supplier = await _db.Suppliers
                .FirstOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId, token)
                .ConfigureAwait(false);
            if (supplier is null)
            {
                return Result.Failure("SUPPLIER_NOT_FOUND", "Supplier was not found.");
            }

            _db.Suppliers.Remove(supplier);
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return Result.Success();
        }, ct).ConfigureAwait(false);

        if (result.IsSuccess)
        {
            await ErpServiceHelpers.WriteAuditAsync(
                _auditWriter,
                tenantId,
                _tenantContext.UserId,
                "Supplier.Deleted",
                "Supplier",
                id,
                null,
                now,
                ct).ConfigureAwait(false);
        }

        return result;
    }

    private async Task<InventoryBalance?> LoadInventoryBalanceForUpdateAsync(
        Guid tenantId,
        Guid warehouseId,
        Guid productId,
        CancellationToken ct)
    {
        if (_db.Database.IsNpgsql())
        {
            var lockedRows = await _db.InventoryBalances
                .FromSqlInterpolated($"""
                    SELECT id, tenant_id, warehouse_id, product_id, qty_on_hand, qty_reserved, version, created_at, updated_at
                    FROM inventory_balances
                    WHERE tenant_id = {tenantId}
                      AND warehouse_id = {warehouseId}
                      AND product_id = {productId}
                    FOR UPDATE
                    """)
                .IgnoreQueryFilters()
                .ToListAsync(ct)
                .ConfigureAwait(false);
            return lockedRows.FirstOrDefault();
        }

        return await _db.InventoryBalances
            .FirstOrDefaultAsync(
                b => b.TenantId == tenantId && b.WarehouseId == warehouseId && b.ProductId == productId,
                ct)
            .ConfigureAwait(false);
    }

    private async Task ClearExistingDefaultWarehouseAsync(
        Guid tenantId,
        Guid? excludingWarehouseId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var existingDefaults = await _db.Warehouses
            .Where(w => w.TenantId == tenantId && w.IsDefault && (!excludingWarehouseId.HasValue || w.Id != excludingWarehouseId.Value))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var existing in existingDefaults)
        {
            existing.IsDefault = false;
            existing.UpdatedAt = now;
        }
    }

    private static (string Code, string Message)? ValidateProductFields(
        string sku,
        string name,
        string unit,
        decimal? costPrice,
        decimal salePrice,
        decimal reorderPoint,
        int leadTimeDays,
        string role)
    {
        if (!string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal) && costPrice.HasValue)
        {
            return ("COST_PRICE_FORBIDDEN", "Only Owner can set or modify product cost price.");
        }

        if (string.IsNullOrWhiteSpace(sku))
        {
            return ("INVALID_SKU", "Product SKU is required.");
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return ("INVALID_NAME", "Product name is required.");
        }

        if (string.IsNullOrWhiteSpace(unit))
        {
            return ("INVALID_UNIT", "Product unit is required.");
        }

        if ((costPrice.HasValue && costPrice.Value < 0m) || salePrice < 0m)
        {
            return ("INVALID_PRICE", "Product prices cannot be negative.");
        }

        if (reorderPoint < 0m || leadTimeDays < 0)
        {
            return ("INVALID_QUANTITY", "Reorder point and lead time days cannot be negative.");
        }

        return null;
    }

    private static (string Code, string Message)? ValidateCodeAndName(string code, string name, string entityLabel)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return ("INVALID_CODE", $"{entityLabel} code is required.");
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return ("INVALID_NAME", $"{entityLabel} name is required.");
        }

        return null;
    }

    private static (string Code, string Message)? ValidateSupplierFields(string code, string name, int paymentTermsDays)
    {
        var baseError = ValidateCodeAndName(code, name, "Supplier");
        if (baseError is not null)
        {
            return baseError;
        }

        return paymentTermsDays < 0
            ? ("INVALID_PAYMENT_TERMS", "Payment terms days cannot be negative.")
            : null;
    }

    private static bool CanViewFinancials(string role)
        => ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.Accountant);

    private static IProductDto MapProductForRole(Product product, string role)
        => CanViewFinancials(role)
            ? new ProductFinancialDto(
                product.Id,
                product.TenantId,
                product.Sku,
                product.Name,
                product.Category,
                product.Unit,
                product.CostPrice,
                product.SalePrice,
                product.ReorderPoint,
                product.LeadTimeDays,
                product.IsActive,
                product.ExternalRefId,
                product.CreatedAt,
                product.UpdatedAt)
            : new ProductOperationalDto(
                product.Id,
                product.TenantId,
                product.Sku,
                product.Name,
                product.Category,
                product.Unit,
                product.SalePrice,
                product.ReorderPoint,
                product.LeadTimeDays,
                product.IsActive,
                product.ExternalRefId,
                product.CreatedAt,
                product.UpdatedAt);

    private static WarehouseDto MapWarehouse(Warehouse w)
        => new(w.Id, w.TenantId, w.Code, w.Name, w.Address, w.IsDefault, w.CreatedAt, w.UpdatedAt);

    private static IInventoryDto MapInventoryForRole(InventoryBalance b, bool isSales)
        => isSales
            ? new InventoryAvailabilityDto(
                b.WarehouseId,
                b.Warehouse?.Code ?? string.Empty,
                b.Warehouse?.Name ?? string.Empty,
                b.ProductId,
                b.Product?.Sku ?? string.Empty,
                b.Product?.Name ?? string.Empty,
                b.QtyAvailable,
                b.UpdatedAt)
            : new InventoryBalanceDto(
                b.Id,
                b.TenantId,
                b.WarehouseId,
                b.Warehouse?.Code ?? string.Empty,
                b.Warehouse?.Name ?? string.Empty,
                b.ProductId,
                b.Product?.Sku ?? string.Empty,
                b.Product?.Name ?? string.Empty,
                b.QtyOnHand,
                b.QtyReserved,
                b.QtyAvailable,
                b.UpdatedAt);

    private static IInventoryTransactionDto MapTransactionForRole(InventoryTransaction t, bool includeUnitCost)
        => includeUnitCost
            ? new InventoryTransactionFinancialDto(
                t.Id,
                t.TenantId,
                t.WarehouseId,
                t.Warehouse?.Code ?? string.Empty,
                t.ProductId,
                t.Product?.Sku ?? string.Empty,
                t.TxnType,
                t.QtyDelta,
                t.UnitCost,
                t.RefType,
                t.RefId,
                t.OccurredAt,
                t.CreatedBy)
            : new InventoryTransactionOperationalDto(
                t.Id,
                t.TenantId,
                t.WarehouseId,
                t.Warehouse?.Code ?? string.Empty,
                t.ProductId,
                t.Product?.Sku ?? string.Empty,
                t.TxnType,
                t.QtyDelta,
                t.RefType,
                t.RefId,
                t.OccurredAt,
                t.CreatedBy);

    private static ICustomerDto MapCustomerForRole(Customer customer, string role)
        => string.Equals(role, WorkspaceRoles.WarehouseManager, StringComparison.Ordinal)
            ? new CustomerShippingDto(customer.Id, customer.Code, customer.Name, customer.Phone, customer.ShippingAddress)
            : MapCustomerFull(customer);

    private static CustomerDto MapCustomerFull(Customer c)
        => new(c.Id, c.TenantId, c.Code, c.Name, c.Email, c.Phone, c.ShippingAddress, c.Segment, c.ExternalRefId, c.CreatedAt, c.UpdatedAt);

    private static SupplierDto MapSupplier(Supplier s)
        => new(s.Id, s.TenantId, s.Code, s.Name, s.Email, s.Phone, s.PaymentTermsDays, s.ExternalRefId, s.CreatedAt, s.UpdatedAt);
}

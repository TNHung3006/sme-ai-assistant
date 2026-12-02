using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Services;

internal static class ErpServiceHelpers
{
    public static bool TryGetTenant(ITenantContext tenantContext, out Guid tenantId, out string role)
    {
        if (tenantContext.TenantId.HasValue && !string.IsNullOrWhiteSpace(tenantContext.WorkspaceRole))
        {
            tenantId = tenantContext.TenantId.Value;
            role = tenantContext.WorkspaceRole;
            return true;
        }

        tenantId = Guid.Empty;
        role = string.Empty;
        return false;
    }

    public static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static bool IsAnyRole(string role, params string[] allowedRoles)
        => allowedRoles.Any(allowed => string.Equals(role, allowed, StringComparison.Ordinal));

    public static bool IsUniqueConstraintViolation(DbUpdateException exception)
    {
        for (var current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is PostgresException pgEx &&
                string.Equals(pgEx.SqlState, PostgresErrorCodes.UniqueViolation, StringComparison.Ordinal))
            {
                return true;
            }

            if (TryGetSqliteErrorCodes(current, out var errorCode, out var extendedCode) &&
                (extendedCode == 2067 ||
                 (errorCode == 19 && current.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsInventoryBalanceUniqueViolation(DbUpdateException exception)
    {
        if (!IsUniqueConstraintViolation(exception))
        {
            return false;
        }

        for (var current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is PostgresException pgEx &&
                pgEx.ConstraintName?.Contains("inventory_balances", StringComparison.OrdinalIgnoreCase) == true)
            {
                return true;
            }

            if (current.Message.Contains("inventory_balances", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsTransientSqliteLock(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (TryGetSqliteErrorCodes(current, out var errorCode, out _) && errorCode is 5 or 6)
            {
                return true;
            }
        }

        return false;
    }

    public static async Task<Result<T>> SaveUniqueAsync<T>(
        DbContext db,
        T entity,
        string conflictCode,
        string conflictMessage,
        CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result<T>.Success(entity);
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            db.ChangeTracker.Clear();
            return Result<T>.Failure(conflictCode, conflictMessage);
        }
    }

    public static async Task<Result<T>> ExecuteWithConcurrencyRetryAsync<T>(
        ErpDbContext db,
        Guid tenantId,
        Func<CancellationToken, Task<Result<T>>> operation,
        int maxAttempts,
        bool retryOnUniqueViolation,
        CancellationToken ct)
    {
        var attempts = db.Database.CurrentTransaction is null ? Math.Max(1, maxAttempts) : 1;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await db.ExecuteInTenantTransactionAsync(tenantId, operation, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < attempts && IsRetryableException(ex, retryOnUniqueViolation))
            {
                db.ChangeTracker.Clear();
                await Task.Delay(Random.Shared.Next(5, 25), ct).ConfigureAwait(false);
            }
        }
    }

    public static async Task<InventoryBalance?> LoadInventoryBalanceForUpdateAsync(
        ErpDbContext db,
        Guid tenantId,
        Guid warehouseId,
        Guid productId,
        CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
        {
            var lockedRows = await db.InventoryBalances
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

        return await db.InventoryBalances
            .FirstOrDefaultAsync(
                b => b.TenantId == tenantId && b.WarehouseId == warehouseId && b.ProductId == productId,
                ct)
            .ConfigureAwait(false);
    }

    public static string GenerateDocumentNumber(string prefix, DateTimeOffset now)
        => $"{prefix}-{now:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";

    public static bool TryResolveDocumentNumber(
        string? rawNumber,
        string prefix,
        DateTimeOffset now,
        string errorCode,
        string label,
        out string resolvedNumber,
        out (string Code, string Message)? error)
    {
        if (rawNumber is not null && string.IsNullOrWhiteSpace(rawNumber))
        {
            resolvedNumber = string.Empty;
            error = (errorCode, $"{label} cannot be blank.");
            return false;
        }

        resolvedNumber = rawNumber is null
            ? GenerateDocumentNumber(prefix, now)
            : rawNumber.Trim();

        if (resolvedNumber.Length > 100)
        {
            error = (errorCode, $"{label} cannot exceed 100 characters.");
            return false;
        }

        error = null;
        return true;
    }

    public static Task<Warehouse?> ResolveWarehouseAsync(
        ErpDbContext db,
        Guid tenantId,
        Guid? warehouseId,
        CancellationToken ct)
        => warehouseId.HasValue
            ? db.Warehouses
                .AsNoTracking()
                .FirstOrDefaultAsync(w => w.Id == warehouseId.Value && w.TenantId == tenantId, ct)
            : db.Warehouses
                .AsNoTracking()
                .FirstOrDefaultAsync(w => w.TenantId == tenantId && w.IsDefault, ct);

    public static async Task<(Dictionary<Guid, Product>? Products, (string Code, string Message)? Error)> LoadActiveProductsAsync(
        ErpDbContext db,
        Guid tenantId,
        IReadOnlyCollection<Guid> productIds,
        CancellationToken ct)
    {
        var products = await db.Products
            .AsNoTracking()
            .Where(p => p.TenantId == tenantId && productIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, ct)
            .ConfigureAwait(false);

        foreach (var productId in productIds)
        {
            if (!products.TryGetValue(productId, out var prod))
            {
                return (null, ("PRODUCT_NOT_FOUND", "Product was not found."));
            }

            if (!prod.IsActive)
            {
                return (null, ("PRODUCT_INACTIVE", $"Product '{prod.Sku}' is inactive."));
            }
        }

        return (products, null);
    }

    public static decimal RoundMoney(decimal value)
        => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    public static Task WriteAuditAsync(
        IAuditWriter auditWriter,
        Guid tenantId,
        Guid? actorUserId,
        string action,
        string entityType,
        Guid entityId,
        object? payloadAfter,
        DateTimeOffset occurredAt,
        CancellationToken ct)
    {
        var afterJson = payloadAfter is null ? null : JsonSerializer.Serialize(payloadAfter);
        return auditWriter.WriteAsync(new AuditEntry(
            tenantId,
            actorUserId,
            "Human",
            action,
            entityType,
            entityId.ToString("D"),
            PayloadAfterJson: afterJson,
            OccurredAt: occurredAt), ct);
    }

    private static bool IsRetryableException(Exception ex, bool retryOnUniqueViolation)
    {
        if (ex is DbUpdateConcurrencyException || IsTransientSqliteLock(ex))
        {
            return true;
        }

        return retryOnUniqueViolation && ex is DbUpdateException dbEx && IsUniqueConstraintViolation(dbEx);
    }

    private static bool TryGetSqliteErrorCodes(Exception exception, out int errorCode, out int extendedCode)
    {
        if (string.Equals(exception.GetType().FullName, "Microsoft.Data.Sqlite.SqliteException", StringComparison.Ordinal))
        {
            var type = exception.GetType();
            errorCode = type.GetProperty("SqliteErrorCode")?.GetValue(exception) is int code ? code : 0;
            extendedCode = type.GetProperty("SqliteExtendedErrorCode")?.GetValue(exception) is int ext ? ext : 0;
            return true;
        }

        errorCode = 0;
        extendedCode = 0;
        return false;
    }
}

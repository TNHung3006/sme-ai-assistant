using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Services;

namespace SmeAssistant.Modules.ErpCore.Services;

/// <summary>
/// Seeds the default workspace warehouse ("MAIN" / "Kho chính") inside a tenant-scoped transaction
/// whenever PlatformAdmin provisions a new workspace tenant.
/// </summary>
public sealed class DefaultWarehouseProvisioningHook : ITenantProvisioningHook
{
    public const string DefaultCode = "MAIN";
    public const string DefaultName = "Kho chính";

    private readonly ErpDbContext _db;
    private readonly TimeProvider _timeProvider;

    public DefaultWarehouseProvisioningHook(ErpDbContext db, TimeProvider timeProvider)
    {
        _db = db;
        _timeProvider = timeProvider;
    }

    public async Task OnTenantProvisionedAsync(TenantProvisionedContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        await _db.ExecuteInTenantTransactionAsync(context.Tenant.Id, async token =>
        {
            var exists = await _db.Warehouses
                .AnyAsync(w => w.TenantId == context.Tenant.Id && (w.IsDefault || w.Code == DefaultCode), token)
                .ConfigureAwait(false);
            if (exists)
            {
                return true;
            }

            var now = _timeProvider.GetUtcNow();
            _db.Warehouses.Add(new Warehouse
            {
                TenantId = context.Tenant.Id,
                Code = DefaultCode,
                Name = DefaultName,
                IsDefault = true,
                CreatedAt = now,
                UpdatedAt = now
            });

            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }
}

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Persistence;

/// <summary>
/// EF Core DbContext for ErpCore with fail-closed tenant Global Query Filters and transaction helpers.
/// </summary>
public sealed class ErpDbContext : DbContext
{
    private static readonly ValueConverter<DateTimeOffset, long> SqliteUtcTicksConverter = new(
        value => value.UtcTicks,
        ticks => new DateTimeOffset(ticks, TimeSpan.Zero));

    private static readonly ValueConverter<DateTimeOffset?, long?> SqliteNullableUtcTicksConverter = new(
        value => value.HasValue ? value.Value.UtcTicks : null,
        ticks => ticks.HasValue ? new DateTimeOffset(ticks.Value, TimeSpan.Zero) : null);

    private readonly ITenantContext _tenantContext;

    public ErpDbContext(DbContextOptions<ErpDbContext> options, ITenantContext tenantContext)
        : base(options)
    {
        ArgumentNullException.ThrowIfNull(tenantContext);
        _tenantContext = tenantContext;
    }

    public Guid? CurrentTenantId => _tenantContext.TenantId;

    public DbSet<Warehouse> Warehouses => Set<Warehouse>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<InventoryBalance> InventoryBalances => Set<InventoryBalance>();
    public DbSet<InventoryTransaction> InventoryTransactions => Set<InventoryTransaction>();
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<Supplier> Suppliers => Set<Supplier>();
    public DbSet<Contract> Contracts => Set<Contract>();

    public async Task<T> ExecuteInTransactionAsync<T>(
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (Database.CurrentTransaction is not null || !Database.IsRelational())
        {
            return await action(ct).ConfigureAwait(false);
        }

        await using var transaction = await Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var result = await action(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }

    public async Task<T> ExecuteInTenantTransactionAsync<T>(
        Guid tenantId,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (Database.CurrentTransaction is not null && _tenantContext.TenantId != tenantId)
        {
            throw new InvalidOperationException(
                $"Cannot switch tenant context from '{_tenantContext.TenantId}' to '{tenantId}' while a database transaction is already active.");
        }

        if (_tenantContext is not MutableTenantContext mutable)
        {
            return await ExecuteInTransactionAsync(action, ct).ConfigureAwait(false);
        }

        var prevTenantId = mutable.TenantId;
        var prevUserId = mutable.UserId;
        var prevRole = mutable.WorkspaceRole;
        var prevAdmin = mutable.IsPlatformAdmin;

        mutable.SetContext(tenantId, prevUserId, prevRole, prevAdmin);
        try
        {
            return await ExecuteInTransactionAsync(action, ct).ConfigureAwait(false);
        }
        finally
        {
            mutable.SetContext(prevTenantId, prevUserId, prevRole, prevAdmin);
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Warehouse>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "warehouses");
            entity.Property(e => e.Code).HasColumnName("code").HasMaxLength(50).IsRequired();
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(200).IsRequired();
            entity.Property(e => e.Address).HasColumnName("address").HasMaxLength(500);
            entity.Property(e => e.IsDefault).HasColumnName("is_default").IsRequired();

            entity.HasIndex(e => new { e.TenantId, e.Code }).IsUnique();
        });

        modelBuilder.Entity<Product>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "products");
            entity.Property(e => e.Sku).HasColumnName("sku").HasMaxLength(100).IsRequired();
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(255).IsRequired();
            entity.Property(e => e.Category).HasColumnName("category").HasMaxLength(100);
            entity.Property(e => e.Unit).HasColumnName("unit").HasMaxLength(50).IsRequired();
            entity.Property(e => e.CostPrice).HasColumnName("cost_price").HasPrecision(18, 2).IsRequired();
            entity.Property(e => e.SalePrice).HasColumnName("sale_price").HasPrecision(18, 2).IsRequired();
            entity.Property(e => e.ReorderPoint).HasColumnName("reorder_point").HasPrecision(18, 4).IsRequired();
            entity.Property(e => e.LeadTimeDays).HasColumnName("lead_time_days").IsRequired();
            entity.Property(e => e.IsActive).HasColumnName("is_active").IsRequired();
            entity.Property(e => e.ExternalRefId).HasColumnName("external_ref_id").HasMaxLength(150);

            entity.HasIndex(e => new { e.TenantId, e.Sku }).IsUnique();
            entity.HasIndex(e => new { e.TenantId, e.ExternalRefId });
        });

        modelBuilder.Entity<InventoryBalance>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "inventory_balances");
            entity.Property(e => e.WarehouseId).HasColumnName("warehouse_id").IsRequired();
            entity.Property(e => e.ProductId).HasColumnName("product_id").IsRequired();
            entity.Property(e => e.QtyOnHand).HasColumnName("qty_on_hand").HasPrecision(18, 4).IsRequired();
            entity.Property(e => e.QtyReserved).HasColumnName("qty_reserved").HasPrecision(18, 4).IsRequired();
            entity.Property(e => e.Version).HasColumnName("version").IsConcurrencyToken().IsRequired();
            entity.Ignore(e => e.QtyAvailable);

            entity.HasIndex(e => new { e.TenantId, e.WarehouseId, e.ProductId }).IsUnique();
            entity.HasOne(e => e.Warehouse)
                .WithMany()
                .HasForeignKey(e => e.WarehouseId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Product)
                .WithMany()
                .HasForeignKey(e => e.ProductId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<InventoryTransaction>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "inventory_transactions");
            entity.Property(e => e.WarehouseId).HasColumnName("warehouse_id").IsRequired();
            entity.Property(e => e.ProductId).HasColumnName("product_id").IsRequired();
            entity.Property(e => e.TxnType).HasColumnName("txn_type").HasMaxLength(20).IsRequired();
            entity.Property(e => e.QtyDelta).HasColumnName("qty_delta").HasPrecision(18, 4).IsRequired();
            entity.Property(e => e.UnitCost).HasColumnName("unit_cost").HasPrecision(18, 2);
            entity.Property(e => e.RefType).HasColumnName("ref_type").HasMaxLength(40).IsRequired();
            entity.Property(e => e.RefId).HasColumnName("ref_id");
            entity.Property(e => e.OccurredAt).HasColumnName("occurred_at").IsRequired();
            entity.Property(e => e.CreatedBy).HasColumnName("created_by");

            entity.HasIndex(e => new { e.TenantId, e.ProductId, e.OccurredAt });
            entity.HasIndex(e => new { e.TenantId, e.WarehouseId, e.ProductId });
            entity.HasOne(e => e.Warehouse)
                .WithMany()
                .HasForeignKey(e => e.WarehouseId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Product)
                .WithMany()
                .HasForeignKey(e => e.ProductId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Customer>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "customers");
            entity.Property(e => e.Code).HasColumnName("code").HasMaxLength(50).IsRequired();
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(255).IsRequired();
            entity.Property(e => e.Email).HasColumnName("email").HasMaxLength(255);
            entity.Property(e => e.Phone).HasColumnName("phone").HasMaxLength(50);
            entity.Property(e => e.ShippingAddress).HasColumnName("shipping_address").HasMaxLength(500);
            entity.Property(e => e.Segment).HasColumnName("segment").HasMaxLength(100);
            entity.Property(e => e.ExternalRefId).HasColumnName("external_ref_id").HasMaxLength(150);

            entity.HasIndex(e => new { e.TenantId, e.Code }).IsUnique();
            entity.HasIndex(e => new { e.TenantId, e.ExternalRefId });
        });

        modelBuilder.Entity<Supplier>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "suppliers");
            entity.Property(e => e.Code).HasColumnName("code").HasMaxLength(50).IsRequired();
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(255).IsRequired();
            entity.Property(e => e.Email).HasColumnName("email").HasMaxLength(255);
            entity.Property(e => e.Phone).HasColumnName("phone").HasMaxLength(50);
            entity.Property(e => e.PaymentTermsDays).HasColumnName("payment_terms_days").IsRequired();
            entity.Property(e => e.ExternalRefId).HasColumnName("external_ref_id").HasMaxLength(150);

            entity.HasIndex(e => new { e.TenantId, e.Code }).IsUnique();
            entity.HasIndex(e => new { e.TenantId, e.ExternalRefId });
        });

        modelBuilder.Entity<Contract>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "contracts");
            entity.Property(e => e.ContractNo).HasColumnName("contract_no").HasMaxLength(100).IsRequired();
            entity.Property(e => e.Title).HasColumnName("title").HasMaxLength(255).IsRequired();
            entity.Property(e => e.CounterpartyType).HasColumnName("counterparty_type").HasMaxLength(30).IsRequired();
            entity.Property(e => e.CounterpartyName).HasColumnName("counterparty_name").HasMaxLength(255).IsRequired();
            entity.Property(e => e.CounterpartyEmail).HasColumnName("counterparty_email").HasMaxLength(255);
            entity.Property(e => e.StartDate).HasColumnName("start_date").IsRequired();
            entity.Property(e => e.EndDate).HasColumnName("end_date").IsRequired();
            entity.Property(e => e.ContractValue).HasColumnName("contract_value").HasPrecision(18, 2).IsRequired();
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(30).IsRequired();
            entity.Property(e => e.DocumentId).HasColumnName("document_id");

            entity.HasIndex(e => new { e.TenantId, e.ContractNo }).IsUnique();
            entity.HasIndex(e => new { e.TenantId, e.DocumentId });
        });

        if (string.Equals(Database.ProviderName, "Microsoft.EntityFrameworkCore.Sqlite", StringComparison.Ordinal))
        {
            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                foreach (var property in entityType.GetProperties())
                {
                    if (property.ClrType == typeof(DateTimeOffset))
                    {
                        property.SetValueConverter(SqliteUtcTicksConverter);
                    }
                    else if (property.ClrType == typeof(DateTimeOffset?))
                    {
                        property.SetValueConverter(SqliteNullableUtcTicksConverter);
                    }
                }
            }
        }
    }

    private void ConfigureTenantScopedEntity<TEntity>(EntityTypeBuilder<TEntity> entity, string tableName)
        where TEntity : TenantScopedEntity
    {
        entity.ToTable(tableName);
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.Property(e => e.TenantId).HasColumnName("tenant_id").IsRequired();
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
        entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();
        entity.HasIndex(e => e.TenantId);
        entity.HasQueryFilter(e => CurrentTenantId.HasValue && e.TenantId == CurrentTenantId.GetValueOrDefault());
    }
}

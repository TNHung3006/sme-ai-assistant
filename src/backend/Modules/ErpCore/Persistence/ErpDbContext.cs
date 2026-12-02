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
    public DbSet<SalesOrder> SalesOrders => Set<SalesOrder>();
    public DbSet<SalesOrderItem> SalesOrderItems => Set<SalesOrderItem>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<PurchaseRequest> PurchaseRequests => Set<PurchaseRequest>();
    public DbSet<PurchaseRequestItem> PurchaseRequestItems => Set<PurchaseRequestItem>();
    public DbSet<GoodsReceipt> GoodsReceipts => Set<GoodsReceipt>();
    public DbSet<GoodsReceiptItem> GoodsReceiptItems => Set<GoodsReceiptItem>();
    public DbSet<ImportJob> ImportJobs => Set<ImportJob>();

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

        modelBuilder.Entity<SalesOrder>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "sales_orders");
            entity.Property(e => e.OrderNo).HasColumnName("order_no").HasMaxLength(100).IsRequired();
            entity.Property(e => e.CustomerId).HasColumnName("customer_id").IsRequired();
            entity.Property(e => e.SalesRepId).HasColumnName("sales_rep_id");
            entity.Property(e => e.WarehouseId).HasColumnName("warehouse_id").IsRequired();
            entity.Property(e => e.OrderDate).HasColumnName("order_date").IsRequired();
            entity.Property(e => e.Origin).HasColumnName("origin").HasMaxLength(30).IsRequired();
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(30).IsRequired();
            entity.Property(e => e.Subtotal).HasColumnName("subtotal").HasPrecision(18, 2).IsRequired();
            entity.Property(e => e.DiscountAmount).HasColumnName("discount_amount").HasPrecision(18, 2).IsRequired();
            entity.Property(e => e.TaxAmount).HasColumnName("tax_amount").HasPrecision(18, 2).IsRequired();
            entity.Property(e => e.TotalAmount).HasColumnName("total_amount").HasPrecision(18, 2).IsRequired();
            entity.Property(e => e.TotalCost).HasColumnName("total_cost").HasPrecision(18, 2).IsRequired();
            entity.Property(e => e.ExternalRefId).HasColumnName("external_ref_id").HasMaxLength(150);
            entity.Property(e => e.Version).HasColumnName("version").IsConcurrencyToken().IsRequired();

            entity.HasIndex(e => new { e.TenantId, e.OrderNo }).IsUnique();
            entity.HasIndex(e => new { e.TenantId, e.SalesRepId });
            entity.HasIndex(e => new { e.TenantId, e.OrderDate });
            entity.HasIndex(e => new { e.TenantId, e.ExternalRefId });

            entity.HasOne(e => e.Customer)
                .WithMany()
                .HasForeignKey(e => e.CustomerId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Warehouse)
                .WithMany()
                .HasForeignKey(e => e.WarehouseId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SalesOrderItem>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "sales_order_items");
            entity.Property(e => e.SalesOrderId).HasColumnName("sales_order_id").IsRequired();
            entity.Property(e => e.ProductId).HasColumnName("product_id").IsRequired();
            entity.Property(e => e.Qty).HasColumnName("qty").HasPrecision(18, 4).IsRequired();
            entity.Property(e => e.UnitPrice).HasColumnName("unit_price").HasPrecision(18, 2).IsRequired();
            entity.Property(e => e.UnitCost).HasColumnName("unit_cost").HasPrecision(18, 2).IsRequired();
            entity.Property(e => e.LineTotal).HasColumnName("line_total").HasPrecision(18, 2).IsRequired();

            entity.HasIndex(e => new { e.TenantId, e.SalesOrderId });
            entity.HasIndex(e => new { e.TenantId, e.ProductId });

            entity.HasOne(e => e.SalesOrder)
                .WithMany(o => o.Items)
                .HasForeignKey(e => e.SalesOrderId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Product)
                .WithMany()
                .HasForeignKey(e => e.ProductId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Invoice>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "invoices");
            entity.Property(e => e.InvoiceNo).HasColumnName("invoice_no").HasMaxLength(100).IsRequired();
            entity.Property(e => e.SalesOrderId).HasColumnName("sales_order_id");
            entity.Property(e => e.CustomerId).HasColumnName("customer_id").IsRequired();
            entity.Property(e => e.IssueDate).HasColumnName("issue_date").IsRequired();
            entity.Property(e => e.DueDate).HasColumnName("due_date").IsRequired();
            entity.Property(e => e.TotalAmount).HasColumnName("total_amount").HasPrecision(18, 2).IsRequired();
            entity.Property(e => e.PaidAmount).HasColumnName("paid_amount").HasPrecision(18, 2).IsRequired();
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(30).IsRequired();
            entity.Property(e => e.Origin).HasColumnName("origin").HasMaxLength(30).IsRequired();
            entity.Property(e => e.ExternalRefId).HasColumnName("external_ref_id").HasMaxLength(150);
            entity.Property(e => e.Version).HasColumnName("version").IsConcurrencyToken().IsRequired();

            entity.HasIndex(e => new { e.TenantId, e.InvoiceNo }).IsUnique();
            entity.HasIndex(e => new { e.TenantId, e.SalesOrderId });
            entity.HasIndex(e => new { e.TenantId, e.DueDate });
            entity.HasIndex(e => new { e.TenantId, e.ExternalRefId });

            entity.HasOne(e => e.SalesOrder)
                .WithMany()
                .HasForeignKey(e => e.SalesOrderId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Customer)
                .WithMany()
                .HasForeignKey(e => e.CustomerId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PurchaseRequest>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "purchase_requests");
            entity.Property(e => e.RequestNo).HasColumnName("request_no").HasMaxLength(100).IsRequired();
            entity.Property(e => e.SupplierId).HasColumnName("supplier_id");
            entity.Property(e => e.WarehouseId).HasColumnName("warehouse_id").IsRequired();
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(30).IsRequired();
            entity.Property(e => e.Source).HasColumnName("source").HasMaxLength(30).IsRequired();
            entity.Property(e => e.TotalQty).HasColumnName("total_qty").HasPrecision(18, 4).IsRequired();
            entity.Property(e => e.EstimatedAmount).HasColumnName("estimated_amount").HasPrecision(18, 2).IsRequired();
            entity.Property(e => e.Reason).HasColumnName("reason").HasMaxLength(1000);
            entity.Property(e => e.CreatedBy).HasColumnName("created_by");
            entity.Property(e => e.ApprovedBy).HasColumnName("approved_by");
            entity.Property(e => e.ApprovedAt).HasColumnName("approved_at");
            entity.Property(e => e.Version).HasColumnName("version").IsConcurrencyToken().IsRequired();

            entity.HasIndex(e => new { e.TenantId, e.RequestNo }).IsUnique();
            entity.HasIndex(e => new { e.TenantId, e.Status });

            entity.HasOne(e => e.Supplier)
                .WithMany()
                .HasForeignKey(e => e.SupplierId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Warehouse)
                .WithMany()
                .HasForeignKey(e => e.WarehouseId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PurchaseRequestItem>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "purchase_request_items");
            entity.Property(e => e.PurchaseRequestId).HasColumnName("purchase_request_id").IsRequired();
            entity.Property(e => e.ProductId).HasColumnName("product_id").IsRequired();
            entity.Property(e => e.QtyRequested).HasColumnName("qty_requested").HasPrecision(18, 4).IsRequired();
            entity.Property(e => e.QtyReceived).HasColumnName("qty_received").HasPrecision(18, 4).IsRequired();
            entity.Property(e => e.UnitCost).HasColumnName("unit_cost").HasPrecision(18, 2).IsRequired();
            entity.Property(e => e.LineTotal).HasColumnName("line_total").HasPrecision(18, 2).IsRequired();

            entity.HasIndex(e => new { e.TenantId, e.PurchaseRequestId });
            entity.HasIndex(e => new { e.TenantId, e.ProductId });

            entity.HasOne(e => e.PurchaseRequest)
                .WithMany(pr => pr.Items)
                .HasForeignKey(e => e.PurchaseRequestId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Product)
                .WithMany()
                .HasForeignKey(e => e.ProductId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<GoodsReceipt>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "goods_receipts");
            entity.Property(e => e.ReceiptNo).HasColumnName("receipt_no").HasMaxLength(100).IsRequired();
            entity.Property(e => e.PurchaseRequestId).HasColumnName("purchase_request_id").IsRequired();
            entity.Property(e => e.WarehouseId).HasColumnName("warehouse_id").IsRequired();
            entity.Property(e => e.SupplierId).HasColumnName("supplier_id");
            entity.Property(e => e.ReceivedAt).HasColumnName("received_at").IsRequired();
            entity.Property(e => e.ReceivedBy).HasColumnName("received_by");
            entity.Property(e => e.Notes).HasColumnName("notes").HasMaxLength(1000);

            entity.HasIndex(e => new { e.TenantId, e.ReceiptNo }).IsUnique();
            entity.HasIndex(e => new { e.TenantId, e.PurchaseRequestId });

            entity.HasOne(e => e.PurchaseRequest)
                .WithMany()
                .HasForeignKey(e => e.PurchaseRequestId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Warehouse)
                .WithMany()
                .HasForeignKey(e => e.WarehouseId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Supplier)
                .WithMany()
                .HasForeignKey(e => e.SupplierId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<GoodsReceiptItem>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "goods_receipt_items");
            entity.Property(e => e.GoodsReceiptId).HasColumnName("goods_receipt_id").IsRequired();
            entity.Property(e => e.ProductId).HasColumnName("product_id").IsRequired();
            entity.Property(e => e.QtyReceived).HasColumnName("qty_received").HasPrecision(18, 4).IsRequired();
            entity.Property(e => e.UnitCost).HasColumnName("unit_cost").HasPrecision(18, 2).IsRequired();

            entity.HasIndex(e => new { e.TenantId, e.GoodsReceiptId });
            entity.HasIndex(e => new { e.TenantId, e.ProductId });

            entity.HasOne(e => e.GoodsReceipt)
                .WithMany(gr => gr.Items)
                .HasForeignKey(e => e.GoodsReceiptId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Product)
                .WithMany()
                .HasForeignKey(e => e.ProductId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ImportJob>(entity =>
        {
            ConfigureTenantScopedEntity(entity, "import_jobs");
            entity.Property(e => e.EntityType).HasColumnName("entity_type").HasMaxLength(30).IsRequired();
            entity.Property(e => e.FileName).HasColumnName("file_name").HasMaxLength(255).IsRequired();
            entity.Property(e => e.FileStorageKey).HasColumnName("file_storage_key").HasMaxLength(500).IsRequired();
            entity.Property(e => e.Status).HasColumnName("status").HasMaxLength(30).IsRequired();
            entity.Property(e => e.ColumnMappingJson).HasColumnName("column_mapping_json");
            entity.Property(e => e.TotalRows).HasColumnName("total_rows").IsRequired();
            entity.Property(e => e.InsertedRows).HasColumnName("inserted_rows").IsRequired();
            entity.Property(e => e.UpdatedRows).HasColumnName("updated_rows").IsRequired();
            entity.Property(e => e.FailedRows).HasColumnName("failed_rows").IsRequired();
            entity.Property(e => e.ErrorReportJson).HasColumnName("error_report_json");
            entity.Property(e => e.CreatedBy).HasColumnName("created_by");
            entity.Property(e => e.CreatedByRole).HasColumnName("created_by_role").HasMaxLength(50);
            entity.Property(e => e.Version).HasColumnName("version").IsConcurrencyToken().IsRequired();

            entity.HasIndex(e => new { e.TenantId, e.Status });
            entity.HasIndex(e => new { e.TenantId, e.CreatedAt });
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

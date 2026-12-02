using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SmeAssistant.Modules.AnomalyAutomation.Contracts;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.ErpCore.Contracts;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.Modules.IdentityTenancy.Domain;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.IntegrationTests.ErpCore;

public sealed class ExternalSyncApiTests
{
    private static readonly JsonSerializerOptions JsonWebOptions = new(JsonSerializerDefaults.Web);

    private static string GetRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "backend", "SmeAssistant.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing src/backend/SmeAssistant.sln.");
    }

    [Fact]
    public async Task SyncOrders_WithValidApiKey_UpsertsIdempotentlyAndDoesNotDeductInventory()
    {
        await using var app = new SyncTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Sync Alpha", "sync-alpha");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        using var whClient = app.CreateAuthorizedClient(tenant.WarehouseToken);
        using var salesClient = app.CreateAuthorizedClient(tenant.SalesToken);

        // Seed warehouse stock = 25, product, customer, and a BuiltInErp order
        var (warehouse, product, customer) = await SeedCatalogAsync(
            ownerClient, whClient, "SKU-SYNC-ORD-1", 50_000m, 120_000m, 25m);

        var builtInResp = await salesClient.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            orderNo = "SO-BUILTIN-001",
            customerId = customer.Id,
            warehouseId = warehouse.Id,
            orderDate = "2026-12-01",
            items = new[] { new { productId = product.Id, qty = 2m, unitPrice = 120_000m } }
        });
        Assert.Equal(HttpStatusCode.Created, builtInResp.StatusCode);

        // Owner creates an API sync key with sync:orders scope
        var keyResp = await ownerClient.PostAsJsonAsync("/api/v1/workspace/api-keys", new
        {
            name = "POS Order Sync",
            scopes = new[] { ApiSyncScopes.Orders }
        });
        Assert.Equal(HttpStatusCode.Created, keyResp.StatusCode);
        var createdKey = (await keyResp.Content.ReadFromJsonAsync<CreateApiSyncKeyResponse>(JsonWebOptions))!;
        Assert.StartsWith("sme_sync_", createdKey.PlaintextKey, StringComparison.Ordinal);
        Assert.Equal(createdKey.PlaintextKey[..14], createdKey.KeyPrefix);

        using var syncClient = app.CreateApiKeyClient(createdKey.PlaintextKey);

        var orderBatch = new
        {
            items = new[]
            {
                new
                {
                    externalRefId = "POS-ORD-1001",
                    orderNo = "POS-2026-1001",
                    customerCode = customer.Code,
                    warehouseCode = warehouse.Code,
                    orderDate = "2026-12-02",
                    status = "Confirmed",
                    discountAmount = 10_000m,
                    taxAmount = 23_000m,
                    items = new[]
                    {
                        new { sku = product.Sku, qty = 3m, unitPrice = 120_000m }
                    }
                }
            }
        };

        // Replay exact same batch TWICE
        var firstSync = await syncClient.PostAsJsonAsync("/api/v1/sync/orders", orderBatch);
        Assert.Equal(HttpStatusCode.OK, firstSync.StatusCode);
        var firstResult = (await firstSync.Content.ReadFromJsonAsync<ExternalSyncBatchResult>(JsonWebOptions))!;
        Assert.Equal(1, firstResult.TotalReceived);
        Assert.Equal(1, firstResult.Inserted);
        Assert.Equal(0, firstResult.Updated);

        var secondSync = await syncClient.PostAsJsonAsync("/api/v1/sync/orders", orderBatch);
        Assert.Equal(HttpStatusCode.OK, secondSync.StatusCode);
        var secondResult = (await secondSync.Content.ReadFromJsonAsync<ExternalSyncBatchResult>(JsonWebOptions))!;
        Assert.Equal(1, secondResult.TotalReceived);
        Assert.Equal(0, secondResult.Inserted);

        // Verify: zero duplicate orders, origin == ExternalSync, zero stock deduction, zero auto-created invoices
        var orders = (await ownerClient.GetFromJsonAsync<List<OrderFinancialDto>>("/api/v1/erp/orders", JsonWebOptions))!;
        var syncedOrders = orders.Where(o => o.ExternalRefId == "POS-ORD-1001").ToList();
        var syncedOrder = Assert.Single(syncedOrders);
        Assert.Equal(OrderOrigins.ExternalSync, syncedOrder.Origin);
        Assert.Equal("POS-2026-1001", syncedOrder.OrderNo);
        Assert.Equal(373_000m, syncedOrder.TotalAmount);
        Assert.Single(syncedOrder.Items);

        var balances = (await ownerClient.GetFromJsonAsync<List<InventoryBalanceDto>>("/api/v1/erp/inventory", JsonWebOptions))!;
        Assert.Equal(25m, Assert.Single(balances).QtyOnHand);

        var txns = (await ownerClient.GetFromJsonAsync<List<InventoryTransactionFinancialDto>>("/api/v1/erp/inventory/transactions", JsonWebOptions))!;
        Assert.DoesNotContain(txns, t => t.RefType == InventoryRefTypes.SalesOrder);

        var invoices = (await ownerClient.GetFromJsonAsync<List<InvoiceDto>>("/api/v1/erp/invoices", JsonWebOptions))!;
        Assert.Empty(invoices);

        // Reject overwriting existing BuiltInErp order -> 409 ORDER_ORIGIN_CONFLICT
        var conflictResp = await syncClient.PostAsJsonAsync("/api/v1/sync/orders", new
        {
            items = new[]
            {
                new
                {
                    externalRefId = "EXT-ATTEMPT-BUILTIN",
                    orderNo = "SO-BUILTIN-001",
                    customerCode = customer.Code,
                    orderDate = "2026-12-02",
                    status = "Confirmed",
                    items = new[] { new { sku = product.Sku, qty = 1m, unitPrice = 120_000m } }
                }
            }
        });
        Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);
        var conflictBody = await conflictResp.Content.ReadAsStringAsync();
        Assert.Contains("ORDER_ORIGIN_CONFLICT", conflictBody, StringComparison.Ordinal);

        // Verify AuditLog entry recorded for ExternalSync.Orders
        var auditLogs = (await ownerClient.GetFromJsonAsync<List<AuditLogDto>>(
            "/api/v1/audit-logs?action=ExternalSync.Orders", JsonWebOptions))!;
        Assert.NotEmpty(auditLogs);
    }

    [Fact]
    public async Task SyncEndpoint_WithRevokedOrWrongScopeApiKey_Returns401Or403()
    {
        await using var app = new SyncTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Auth Guard Co", "auth-guard");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        using var salesClient = app.CreateAuthorizedClient(tenant.SalesToken);

        // Non-Owner cannot manage API keys
        var nonOwnerCreate = await salesClient.PostAsJsonAsync("/api/v1/workspace/api-keys", new
        {
            name = "Illegal Key",
            scopes = new[] { ApiSyncScopes.Products }
        });
        Assert.Equal(HttpStatusCode.Forbidden, nonOwnerCreate.StatusCode);

        // Missing X-API-Key -> 401
        using var anonClient = app.CreateClient();
        var missingResp = await anonClient.PostAsJsonAsync("/api/v1/sync/products", new { items = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.Unauthorized, missingResp.StatusCode);

        // Create key scoped ONLY to sync:products
        var createResp = await ownerClient.PostAsJsonAsync("/api/v1/workspace/api-keys", new
        {
            name = "Catalog Sync Key",
            scopes = new[] { ApiSyncScopes.Products }
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = (await createResp.Content.ReadFromJsonAsync<CreateApiSyncKeyResponse>(JsonWebOptions))!;

        // GET /api/v1/workspace/api-keys NEVER returns plaintext key or hash
        var listResp = await ownerClient.GetAsync("/api/v1/workspace/api-keys");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        var listJson = await listResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(created.PlaintextKey, listJson, StringComparison.Ordinal);
        Assert.DoesNotContain("keyHash", listJson, StringComparison.OrdinalIgnoreCase);

        var listItems = (await ownerClient.GetFromJsonAsync<List<ApiSyncKeyDto>>("/api/v1/workspace/api-keys", JsonWebOptions))!;
        var keyDto = Assert.Single(listItems);
        Assert.Equal(created.KeyPrefix, keyDto.KeyPrefix);
        Assert.True(keyDto.IsActive);

        // Valid key with sync:products calling /api/v1/sync/orders -> 403 Forbidden
        using var productsKeyClient = app.CreateApiKeyClient(created.PlaintextKey);
        var wrongScopeResp = await productsKeyClient.PostAsJsonAsync("/api/v1/sync/orders", new { items = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.Forbidden, wrongScopeResp.StatusCode);

        // Revoke key -> calling /api/v1/sync/products returns 401 Unauthorized
        var revokeResp = await ownerClient.DeleteAsync($"/api/v1/workspace/api-keys/{created.Id}");
        Assert.Equal(HttpStatusCode.NoContent, revokeResp.StatusCode);

        var revokedCall = await productsKeyClient.PostAsJsonAsync("/api/v1/sync/products", new
        {
            items = new[]
            {
                new { externalRefId = "P-1", sku = "SKU-REV-1", name = "Revoked Test", unit = "pcs", salePrice = 10_000m }
            }
        });
        Assert.Equal(HttpStatusCode.Unauthorized, revokedCall.StatusCode);

        // Expired key -> 401 Unauthorized
        var expiredKeyResp = await ownerClient.PostAsJsonAsync("/api/v1/workspace/api-keys", new
        {
            name = "Soon Expired Key",
            scopes = new[] { ApiSyncScopes.Products },
            expiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        });
        Assert.Equal(HttpStatusCode.Created, expiredKeyResp.StatusCode);
        var expiredCreated = (await expiredKeyResp.Content.ReadFromJsonAsync<CreateApiSyncKeyResponse>(JsonWebOptions))!;

        using (var scope = app.Services.CreateScope())
        {
            var idDb = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var row = await idDb.ApiSyncKeys.IgnoreQueryFilters().SingleAsync(k => k.Id == expiredCreated.Id);
            row.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await idDb.SaveChangesAsync();
        }

        using var expiredClient = app.CreateApiKeyClient(expiredCreated.PlaintextKey);
        var expiredCall = await expiredClient.PostAsJsonAsync("/api/v1/sync/products", new
        {
            items = new[]
            {
                new { externalRefId = "P-2", sku = "SKU-EXP-1", name = "Expired Test", unit = "pcs", salePrice = 10_000m }
            }
        });
        Assert.Equal(HttpStatusCode.Unauthorized, expiredCall.StatusCode);
    }

    [Fact]
    public async Task SyncInventoryAndProducts_UpdatesBalancesWithinKeyTenantOnly()
    {
        await using var app = new SyncTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Tenant Alpha", "tenant-alpha-sync");
        var tenantB = await app.BootstrapTenantWithAllRolesAsync("Tenant Beta", "tenant-beta-sync");

        using var ownerA = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var ownerB = app.CreateAuthorizedClient(tenantB.OwnerToken);
        using var whB = app.CreateAuthorizedClient(tenantB.WarehouseToken);

        // Seed a product in Tenant B with the SAME SKU so we can prove Tenant A's key cannot touch Tenant B
        await SeedCatalogAsync(ownerB, whB, "SKU-SHARED-01", 20_000m, 40_000m, 99m);

        // Create key for Tenant A with all sync scopes
        var keyResp = await ownerA.PostAsJsonAsync("/api/v1/workspace/api-keys", new
        {
            name = "Full ERP Sync A",
            scopes = new[] { ApiSyncScopes.Products, ApiSyncScopes.Inventory, ApiSyncScopes.Invoices }
        });
        Assert.Equal(HttpStatusCode.Created, keyResp.StatusCode);
        var keyA = (await keyResp.Content.ReadFromJsonAsync<CreateApiSyncKeyResponse>(JsonWebOptions))!;

        using var syncClientA = app.CreateApiKeyClient(keyA.PlaintextKey);

        // Attempt to pass Tenant B's tenantId in the payload -> MUST be ignored; writes to Tenant A only
        var syncProductsResp = await syncClientA.PostAsJsonAsync("/api/v1/sync/products", new
        {
            tenantId = tenantB.TenantId,
            items = new[]
            {
                new
                {
                    tenantId = tenantB.TenantId,
                    externalRefId = "ERP-PROD-01",
                    sku = "SKU-SHARED-01",
                    name = "Synced Product Alpha",
                    category = "Beverages",
                    unit = "chai",
                    costPrice = 15_000m,
                    salePrice = 30_000m,
                    reorderPoint = 10m,
                    leadTimeDays = 3,
                    isActive = true
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, syncProductsResp.StatusCode);

        // Replay product sync updating name by externalRefId
        var replayProductsResp = await syncClientA.PostAsJsonAsync("/api/v1/sync/products", new
        {
            items = new[]
            {
                new
                {
                    externalRefId = "ERP-PROD-01",
                    sku = "SKU-SHARED-01",
                    name = "Synced Product Alpha v2",
                    category = "Beverages",
                    unit = "chai",
                    costPrice = 16_000m,
                    salePrice = 32_000m
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, replayProductsResp.StatusCode);
        var replayProdResult = (await replayProductsResp.Content.ReadFromJsonAsync<ExternalSyncBatchResult>(JsonWebOptions))!;
        Assert.Equal(0, replayProdResult.Inserted);
        Assert.Equal(1, replayProdResult.Updated);

        var productsA = (await ownerA.GetFromJsonAsync<List<ProductFinancialDto>>("/api/v1/erp/products", JsonWebOptions))!;
        Assert.Single(productsA);
        Assert.Equal("Synced Product Alpha v2", productsA[0].Name);

        // Sync inventory to Tenant A's default warehouse (omitting warehouseCode), even with spoofed tenantId
        var syncInv1 = await syncClientA.PostAsJsonAsync("/api/v1/sync/inventory", new
        {
            tenantId = tenantB.TenantId,
            items = new[]
            {
                new { tenantId = tenantB.TenantId, sku = "SKU-SHARED-01", qtyOnHand = 42m }
            }
        });
        Assert.Equal(HttpStatusCode.OK, syncInv1.StatusCode);

        // Replay exact same qtyOnHand = 42 -> delta == 0 -> MUST NOT create a second ADJUST transaction
        var syncInvReplay = await syncClientA.PostAsJsonAsync("/api/v1/sync/inventory", new
        {
            items = new[]
            {
                new { sku = "SKU-SHARED-01", qtyOnHand = 42m }
            }
        });
        Assert.Equal(HttpStatusCode.OK, syncInvReplay.StatusCode);

        // Verify Tenant A balance = 42 and exactly 1 ADJUST ExternalSync transaction
        var balancesA = (await ownerA.GetFromJsonAsync<List<InventoryBalanceDto>>("/api/v1/erp/inventory", JsonWebOptions))!;
        Assert.Equal(42m, Assert.Single(balancesA).QtyOnHand);

        var txnsA = (await ownerA.GetFromJsonAsync<List<InventoryTransactionFinancialDto>>("/api/v1/erp/inventory/transactions", JsonWebOptions))!;
        var adjustTxn = Assert.Single(txnsA);
        Assert.Equal(InventoryTxnTypes.Adjust, adjustTxn.TxnType);
        Assert.Equal(InventoryRefTypes.ExternalSync, adjustTxn.RefType);
        Assert.Equal(42m, adjustTxn.QtyDelta);

        // Verify Tenant B is completely untouched!
        var productsB = (await ownerB.GetFromJsonAsync<List<ProductFinancialDto>>("/api/v1/erp/products", JsonWebOptions))!;
        Assert.Equal("Product SKU-SHARED-01", Assert.Single(productsB).Name);
        var balancesB = (await ownerB.GetFromJsonAsync<List<InventoryBalanceDto>>("/api/v1/erp/inventory", JsonWebOptions))!;
        Assert.Equal(99m, Assert.Single(balancesB).QtyOnHand);

        // Sync invoices idempotently + reject overwriting BuiltInErp invoice
        var custAResp = await ownerA.PostAsJsonAsync("/api/v1/erp/customers", new { code = "KH-SYNC-A", name = "Khach Hang A" });
        Assert.Equal(HttpStatusCode.Created, custAResp.StatusCode);

        var syncInvBatch = new
        {
            items = new[]
            {
                new
                {
                    externalRefId = "EXT-INV-100",
                    invoiceNo = "INV-EXT-100",
                    customerCode = "KH-SYNC-A",
                    issueDate = "2026-12-01",
                    dueDate = "2026-12-16",
                    totalAmount = 500_000m,
                    paidAmount = 200_000m
                }
            }
        };

        var invSync1 = await syncClientA.PostAsJsonAsync("/api/v1/sync/invoices", syncInvBatch);
        Assert.Equal(HttpStatusCode.OK, invSync1.StatusCode);
        var invSync2 = await syncClientA.PostAsJsonAsync("/api/v1/sync/invoices", syncInvBatch);
        Assert.Equal(HttpStatusCode.OK, invSync2.StatusCode);

        var invoicesA = (await ownerA.GetFromJsonAsync<List<InvoiceDto>>("/api/v1/erp/invoices", JsonWebOptions))!;
        var syncedInv = Assert.Single(invoicesA);
        Assert.Equal(OrderOrigins.ExternalSync, syncedInv.Origin);
        Assert.Equal(InvoiceStatuses.PartiallyPaid, syncedInv.Status);

        // Seed a BuiltInErp invoice in Tenant A and verify ExternalSync cannot overwrite it
        using (var scope = app.Services.CreateScope())
        {
            var erpDb = scope.ServiceProvider.GetRequiredService<ErpDbContext>();
            var custA = await erpDb.Customers.IgnoreQueryFilters().FirstAsync(c => c.TenantId == tenantA.TenantId);
            erpDb.Invoices.Add(new Invoice
            {
                TenantId = tenantA.TenantId,
                InvoiceNo = "INV-BUILTIN-900",
                CustomerId = custA.Id,
                IssueDate = new DateOnly(2026, 12, 1),
                DueDate = new DateOnly(2026, 12, 16),
                TotalAmount = 300_000m,
                PaidAmount = 0m,
                Status = InvoiceStatuses.Unpaid,
                Origin = OrderOrigins.BuiltInErp
            });
            await erpDb.SaveChangesAsync();
        }

        var invConflict = await syncClientA.PostAsJsonAsync("/api/v1/sync/invoices", new
        {
            items = new[]
            {
                new
                {
                    invoiceNo = "INV-BUILTIN-900",
                    customerCode = "KH-SYNC-A",
                    totalAmount = 100_000m
                }
            }
        });
        Assert.Equal(HttpStatusCode.Conflict, invConflict.StatusCode);
        var invConflictBody = await invConflict.Content.ReadAsStringAsync();
        Assert.Contains("INVOICE_ORIGIN_CONFLICT", invConflictBody, StringComparison.Ordinal);

        // Verify AuditLog entries exist for ExternalSync.Products, Inventory, Invoices
        var allLogs = (await ownerA.GetFromJsonAsync<List<AuditLogDto>>("/api/v1/audit-logs", JsonWebOptions))!;
        Assert.Contains(allLogs, l => l.Action == "ExternalSync.Products");
        Assert.Contains(allLogs, l => l.Action == "ExternalSync.Inventory");
        Assert.Contains(allLogs, l => l.Action == "ExternalSync.Invoices");
    }

    [Fact]
    public void RlsPoliciesScript_EnablesForceRlsAndDefinerLookupForApiSyncKeys()
    {
        var scriptPath = Path.Combine(GetRepoRoot(), "database", "scripts", "02_rls_policies.sql");
        Assert.True(File.Exists(scriptPath), $"Missing script at {scriptPath}");

        var sql = File.ReadAllText(scriptPath);

        Assert.Matches(new Regex(@"ALTER\s+TABLE\s+api_sync_keys\s+ENABLE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"ALTER\s+TABLE\s+api_sync_keys\s+FORCE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"CREATE\s+POLICY\s+tenant_isolation_api_sync_keys\s+ON\s+api_sync_keys", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"GRANT\s+SELECT,\s*INSERT,\s*UPDATE,\s*DELETE\s+ON\s+api_sync_keys\s+TO\s+app_rw_role\s*;", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"REVOKE\s+ALL\s+ON\s+api_sync_keys\s+FROM\s+ai_connector,\s*ai_ro_owner,\s*ai_ro_accountant,\s*ai_ro_warehouse,\s*ai_ro_sales\s*;", RegexOptions.IgnoreCase), sql);

        Assert.Matches(new Regex(@"CREATE\s+OR\s+REPLACE\s+FUNCTION\s+fn_lookup_api_sync_key_by_hash\s*\(\s*p_key_hash\s+text\s*\)", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"SECURITY\s+DEFINER[\s\S]*SET\s+search_path\s*=\s*public,\s*pg_temp[\s\S]*FROM\s+public\.api_sync_keys", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"REVOKE\s+ALL\s+ON\s+FUNCTION\s+fn_lookup_api_sync_key_by_hash\s*\(\s*text\s*\)\s+FROM\s+PUBLIC,\s*ai_connector,\s*ai_ro_owner,\s*ai_ro_accountant,\s*ai_ro_warehouse,\s*ai_ro_sales\s*;", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"GRANT\s+EXECUTE\s+ON\s+FUNCTION\s+fn_lookup_api_sync_key_by_hash\s*\(\s*text\s*\)\s+TO\s+app_rw_role\s*;", RegexOptions.IgnoreCase), sql);
    }

    private static async Task<(WarehouseDto Warehouse, ProductFinancialDto Product, CustomerDto Customer)> SeedCatalogAsync(
        HttpClient ownerClient,
        HttpClient whClient,
        string sku,
        decimal costPrice,
        decimal salePrice,
        decimal initialQty)
    {
        var warehouses = (await ownerClient.GetFromJsonAsync<List<WarehouseDto>>("/api/v1/erp/warehouses", JsonWebOptions))!;
        var warehouse = warehouses.First(w => w.IsDefault);

        var prodResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/products", new
        {
            sku,
            name = $"Product {sku}",
            category = "General",
            unit = "pcs",
            costPrice,
            salePrice,
            reorderPoint = 5m,
            leadTimeDays = 3,
            isActive = true
        });
        prodResp.EnsureSuccessStatusCode();
        var product = (await prodResp.Content.ReadFromJsonAsync<ProductFinancialDto>(JsonWebOptions))!;

        var adjResp = await whClient.PostAsJsonAsync("/api/v1/erp/inventory/adjustments", new
        {
            warehouseId = warehouse.Id,
            productId = product.Id,
            qtyDelta = initialQty
        });
        adjResp.EnsureSuccessStatusCode();

        var custResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/customers", new
        {
            code = $"CUST-{sku}",
            name = $"Customer {sku}",
            email = "cust@example.vn"
        });
        custResp.EnsureSuccessStatusCode();
        var customer = (await custResp.Content.ReadFromJsonAsync<CustomerDto>(JsonWebOptions))!;

        return (warehouse, product, customer);
    }

    private sealed record TenantRoleBundle(
        Guid TenantId,
        string OwnerToken,
        string WarehouseToken,
        string SalesToken);

    private sealed class SyncTestFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"sme_sync_test_{Guid.NewGuid():N}.db");
        private readonly string _connectionString;

        public SyncTestFactory()
        {
            _connectionString = $"Data Source={_dbPath};Default Timeout=5";
        }

        public async Task InitializeAsync()
        {
            await using var setupConn = new SqliteConnection(_connectionString);
            await setupConn.OpenAsync();
            await using (var walCmd = setupConn.CreateCommand())
            {
                walCmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
                await walCmd.ExecuteNonQueryAsync();
            }

            using var scope = Services.CreateScope();
            var identityDb = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            await identityDb.Database.EnsureCreatedAsync();

            var erpDb = scope.ServiceProvider.GetRequiredService<ErpDbContext>();
            await erpDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();

            var anomalyDb = scope.ServiceProvider.GetRequiredService<AnomalyAutomationDbContext>();
            await anomalyDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
        }

        public HttpClient CreateAuthorizedClient(string accessToken)
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            return client;
        }

        public HttpClient CreateApiKeyClient(string apiKey)
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Add("X-API-Key", apiKey);
            return client;
        }

        public async Task<TenantRoleBundle> BootstrapTenantWithAllRolesAsync(string name, string slug)
        {
            var adminToken = await EnsureAdminTokenAsync();
            using var adminClient = CreateAuthorizedClient(adminToken);

            var provisionResp = await adminClient.PostAsJsonAsync("/api/v1/admin/tenants", new
            {
                name,
                slug,
                plan = "Pro",
                timezone = "Asia/Ho_Chi_Minh",
                currencyCode = "VND",
                replyToEmail = $"billing@{slug}.vn",
                monthlyTokenQuota = 2_000_000L,
                ownerEmail = $"owner@{slug}.vn"
            });
            provisionResp.EnsureSuccessStatusCode();
            var provisioned = (await provisionResp.Content.ReadFromJsonAsync<ProvisionTenantResponse>(JsonWebOptions))!;

            using var anonClient = CreateClient();
            var ownerAuth = await AcceptInvitationAsync(anonClient, provisioned.OwnerInvitation.InviteToken, "Owner User");
            using var ownerClient = CreateAuthorizedClient(ownerAuth.AccessToken);

            var whToken = await InviteAndAcceptAsync(ownerClient, anonClient, $"wh@{slug}.vn", WorkspaceRoles.WarehouseManager, "Warehouse User");
            var salesToken = await InviteAndAcceptAsync(ownerClient, anonClient, $"sales@{slug}.vn", WorkspaceRoles.SalesStaff, "Sales User");

            return new TenantRoleBundle(
                provisioned.Tenant.Id,
                ownerAuth.AccessToken,
                whToken,
                salesToken);
        }

        private async Task<string> EnsureAdminTokenAsync()
        {
            const string adminEmail = "sync-platform-admin@sme.local";
            const string adminPass = "AdminPass123!";

            using (var scope = Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
                if (!await db.Users.AnyAsync(u => u.Email == adminEmail))
                {
                    db.Users.Add(new User
                    {
                        Email = adminEmail,
                        PasswordHash = BCrypt.Net.BCrypt.HashPassword(adminPass),
                        FullName = "Platform Root",
                        SystemRole = SystemRoles.PlatformAdmin,
                        IsActive = true
                    });
                    await db.SaveChangesAsync();
                }
            }

            using var client = CreateClient();
            var loginResp = await client.PostAsJsonAsync("/api/v1/auth/login", new
            {
                email = adminEmail,
                password = adminPass
            });
            loginResp.EnsureSuccessStatusCode();
            return (await loginResp.Content.ReadFromJsonAsync<AuthResponse>(JsonWebOptions))!.AccessToken;
        }

        private static async Task<string> InviteAndAcceptAsync(
            HttpClient ownerClient,
            HttpClient anonClient,
            string email,
            string role,
            string fullName)
        {
            var inviteResp = await ownerClient.PostAsJsonAsync("/api/v1/workspace/invitations", new { email, role });
            inviteResp.EnsureSuccessStatusCode();
            var invite = (await inviteResp.Content.ReadFromJsonAsync<InviteMemberResponse>(JsonWebOptions))!;
            var auth = await AcceptInvitationAsync(anonClient, invite.InviteToken, fullName);
            return auth.AccessToken;
        }

        private static async Task<AuthResponse> AcceptInvitationAsync(HttpClient anonClient, string token, string fullName)
        {
            var resp = await anonClient.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
            {
                token,
                password = "MemberPass123!",
                fullName
            });
            resp.EnsureSuccessStatusCode();
            return (await resp.Content.ReadFromJsonAsync<AuthResponse>(JsonWebOptions))!;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:Provider"] = "Sqlite",
                    ["ConnectionStrings:DefaultConnection"] = _connectionString,
                    ["Hangfire:EnableServer"] = "false",
                    ["Jwt:Issuer"] = "SmeAssistant",
                    ["Jwt:Audience"] = "SmeAssistant.Client",
                    ["Jwt:SigningKey"] = "TEST_ONLY_SIGNING_KEY_AT_LEAST_32_CHARS_LONG!",
                    ["Jwt:AccessTokenMinutes"] = "15",
                    ["Jwt:RefreshTokenDays"] = "7"
                });
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
            {
                var path = _dbPath + suffix;
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }
    }
}

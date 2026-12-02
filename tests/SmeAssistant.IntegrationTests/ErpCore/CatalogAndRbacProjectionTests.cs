using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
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
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.ErpCore.Contracts;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.Modules.IdentityTenancy.Domain;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Persistence;
using SmeAssistant.SharedKernel.Tenancy;
using Testcontainers.PostgreSql;

namespace SmeAssistant.IntegrationTests.ErpCore;

public sealed class CatalogAndRbacProjectionTests
{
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
    public async Task GetProducts_AsWarehouseManagerOrSalesStaff_OmitsCostPriceField()
    {
        await using var app = new ErpTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Alpha SME", "alpha-sme");

        using var ownerClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var accountantClient = app.CreateAuthorizedClient(tenantA.AccountantToken);
        using var warehouseClient = app.CreateAuthorizedClient(tenantA.WarehouseToken);
        using var salesClient = app.CreateAuthorizedClient(tenantA.SalesToken);

        // Owner creates a product with costPrice and salePrice
        var createResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/products", new
        {
            sku = "SKU-001",
            name = "Van công nghiệp DN50",
            category = "Phụ tùng",
            unit = "Cái",
            costPrice = 120_000m,
            salePrice = 195_000m,
            reorderPoint = 10m,
            leadTimeDays = 5
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var createdProduct = await createResp.Content.ReadFromJsonAsync<ProductFinancialDto>();
        Assert.NotNull(createdProduct);
        Assert.Equal(120_000m, createdProduct.CostPrice);
        Assert.Equal(195_000m, createdProduct.SalePrice);

        // Owner & Accountant receive costPrice in raw JSON
        foreach (var privilegedClient in new[] { ownerClient, accountantClient })
        {
            var listJson = await privilegedClient.GetStringAsync("/api/v1/erp/products");
            Assert.Contains("costPrice", listJson, StringComparison.Ordinal);

            var listItems = JsonSerializer.Deserialize<List<ProductFinancialDto>>(listJson, JsonWebOptions);
            Assert.NotNull(listItems);
            Assert.Single(listItems);
            Assert.Equal(120_000m, listItems[0].CostPrice);

            var singleJson = await privilegedClient.GetStringAsync($"/api/v1/erp/products/{createdProduct.Id}");
            Assert.Contains("costPrice", singleJson, StringComparison.Ordinal);
        }

        // Accountant cannot create or update products
        var accCreateResp = await accountantClient.PostAsJsonAsync("/api/v1/erp/products", new
        {
            sku = "SKU-ACC",
            name = "Blocked",
            unit = "Cái",
            salePrice = 100m
        });
        Assert.Equal(HttpStatusCode.Forbidden, accCreateResp.StatusCode);

        // WarehouseManager & SalesStaff MUST NOT see costPrice / cost_price in raw JSON
        foreach (var redactedClient in new[] { warehouseClient, salesClient })
        {
            var listJson = await redactedClient.GetStringAsync("/api/v1/erp/products");
            Assert.DoesNotContain("costPrice", listJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("cost_price", listJson, StringComparison.OrdinalIgnoreCase);

            var singleJson = await redactedClient.GetStringAsync($"/api/v1/erp/products/{createdProduct.Id}");
            Assert.DoesNotContain("costPrice", singleJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("cost_price", singleJson, StringComparison.OrdinalIgnoreCase);
        }

        // SalesStaff cannot create or update products
        var salesCreateResp = await salesClient.PostAsJsonAsync("/api/v1/erp/products", new
        {
            sku = "SKU-SALES",
            name = "Blocked",
            unit = "Cái",
            salePrice = 100m
        });
        Assert.Equal(HttpStatusCode.Forbidden, salesCreateResp.StatusCode);

        // WarehouseManager CAN create a product (omitting costPrice) and response omits costPrice
        var whCreateResp = await warehouseClient.PostAsJsonAsync("/api/v1/erp/products", new
        {
            sku = "SKU-WH-002",
            name = "Khớp nối inox",
            category = "Phụ tùng",
            unit = "Bộ",
            salePrice = 85_000m,
            reorderPoint = 15m,
            leadTimeDays = 3
        });
        Assert.Equal(HttpStatusCode.Created, whCreateResp.StatusCode);
        var whCreateJson = await whCreateResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("costPrice", whCreateJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cost_price", whCreateJson, StringComparison.OrdinalIgnoreCase);

        // WarehouseManager CAN update operational fields without modifying costPrice (original 120_000m preserved)
        var whUpdateResp = await warehouseClient.PutAsJsonAsync($"/api/v1/erp/products/{createdProduct.Id}", new
        {
            sku = "SKU-001",
            name = "Van công nghiệp DN50 (Updated)",
            category = "Phụ tùng",
            unit = "Cái",
            salePrice = 210_000m,
            reorderPoint = 12m,
            leadTimeDays = 4,
            isActive = true
        });
        Assert.Equal(HttpStatusCode.OK, whUpdateResp.StatusCode);
        var whUpdateJson = await whUpdateResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("costPrice", whUpdateJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cost_price", whUpdateJson, StringComparison.OrdinalIgnoreCase);

        // WarehouseManager CANNOT set or modify costPrice
        var whForbiddenCostCreate = await warehouseClient.PostAsJsonAsync("/api/v1/erp/products", new
        {
            sku = "SKU-FORBID",
            name = "Forbidden Cost",
            unit = "Cái",
            costPrice = 50_000m,
            salePrice = 100_000m
        });
        Assert.Equal(HttpStatusCode.Forbidden, whForbiddenCostCreate.StatusCode);

        var whForbiddenCostUpdate = await warehouseClient.PutAsJsonAsync($"/api/v1/erp/products/{createdProduct.Id}", new
        {
            sku = "SKU-001",
            name = "Van công nghiệp DN50 (Tamper)",
            unit = "Cái",
            costPrice = 1m,
            salePrice = 210_000m,
            reorderPoint = 12m,
            leadTimeDays = 4,
            isActive = true
        });
        Assert.Equal(HttpStatusCode.Forbidden, whForbiddenCostUpdate.StatusCode);

        // Confirm Owner still sees preserved costPrice = 120_000m and updated operational fields
        var ownerVerify = await ownerClient.GetFromJsonAsync<ProductFinancialDto>($"/api/v1/erp/products/{createdProduct.Id}");
        Assert.NotNull(ownerVerify);
        Assert.Equal(120_000m, ownerVerify.CostPrice);
        Assert.Equal(210_000m, ownerVerify.SalePrice);
        Assert.Equal("Van công nghiệp DN50 (Updated)", ownerVerify.Name);

        // WarehouseManager cannot delete products (OwnerOnly)
        Assert.Equal(HttpStatusCode.Forbidden, (await warehouseClient.DeleteAsync($"/api/v1/erp/products/{createdProduct.Id}")).StatusCode);
    }

    [Fact]
    public async Task GetCustomers_AsSalesStaff_ReturnsAllWorkspaceCustomersOnlyWithinTenant()
    {
        await using var app = new ErpTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Tenant A", "tenant-a");
        var tenantB = await app.BootstrapTenantWithAllRolesAsync("Tenant B", "tenant-b");

        using var ownerAClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var salesAClient = app.CreateAuthorizedClient(tenantA.SalesToken);
        using var accAClient = app.CreateAuthorizedClient(tenantA.AccountantToken);
        using var ownerBClient = app.CreateAuthorizedClient(tenantB.OwnerToken);

        // Owner A creates Customer A1; SalesStaff A creates Customer A2 (even with spoofed tenantId in body)
        var custA1Resp = await ownerAClient.PostAsJsonAsync("/api/v1/erp/customers", new
        {
            code = "CUST-A1",
            name = "Công ty Minh Phát",
            email = "contact@minhphat.vn",
            phone = "0901111111",
            shippingAddress = "12 Nguyễn Trãi, Q1",
            segment = "Enterprise"
        });
        Assert.Equal(HttpStatusCode.Created, custA1Resp.StatusCode);
        var custA1 = await custA1Resp.Content.ReadFromJsonAsync<CustomerDto>();
        Assert.NotNull(custA1);

        var custA2Resp = await salesAClient.PostAsJsonAsync("/api/v1/erp/customers", new
        {
            tenantId = tenantB.TenantId, // Must be ignored
            code = "CUST-A2",
            name = "Cửa hàng Hòa Bình",
            email = "sales@hoabinh.vn",
            phone = "0902222222",
            shippingAddress = "45 Lê Lợi, Q3",
            segment = "Retail"
        });
        Assert.Equal(HttpStatusCode.Created, custA2Resp.StatusCode);
        var custA2 = await custA2Resp.Content.ReadFromJsonAsync<CustomerDto>();
        Assert.NotNull(custA2);
        Assert.Equal(tenantA.TenantId, custA2.TenantId);

        // Tenant B creates Customer B1
        var custB1Resp = await ownerBClient.PostAsJsonAsync("/api/v1/erp/customers", new
        {
            code = "CUST-B1",
            name = "Khách hàng Tenant B",
            email = "b@tenantb.vn",
            phone = "0903333333",
            shippingAddress = "99 Hai Bà Trưng"
        });
        Assert.Equal(HttpStatusCode.Created, custB1Resp.StatusCode);
        var custB1 = await custB1Resp.Content.ReadFromJsonAsync<CustomerDto>();
        Assert.NotNull(custB1);

        // SalesStaff A sees ALL Tenant A workspace customers (both Owner-created & Sales-created), zero from Tenant B
        var salesList = await salesAClient.GetFromJsonAsync<List<CustomerDto>>("/api/v1/erp/customers");
        Assert.NotNull(salesList);
        Assert.Equal(2, salesList.Count);
        Assert.All(salesList, c => Assert.Equal(tenantA.TenantId, c.TenantId));
        Assert.Contains(salesList, c => c.Code == "CUST-A1");
        Assert.Contains(salesList, c => c.Code == "CUST-A2");

        // Cross-tenant GET by id returns 404 NotFound
        var crossTenantGet = await salesAClient.GetAsync($"/api/v1/erp/customers/{custB1.Id}");
        Assert.Equal(HttpStatusCode.NotFound, crossTenantGet.StatusCode);

        // Accountant can read all workspace customers, blocked from creating
        var accList = await accAClient.GetFromJsonAsync<List<CustomerDto>>("/api/v1/erp/customers");
        Assert.NotNull(accList);
        Assert.Equal(2, accList.Count);

        var accCreate = await accAClient.PostAsJsonAsync("/api/v1/erp/customers", new
        {
            code = "CUST-ACC",
            name = "Blocked"
        });
        Assert.Equal(HttpStatusCode.Forbidden, accCreate.StatusCode);

        // SalesStaff cannot update or delete customers (OwnerOnly)
        Assert.Equal(HttpStatusCode.Forbidden, (await salesAClient.PutAsJsonAsync($"/api/v1/erp/customers/{custA1.Id}", new
        {
            code = "CUST-A1",
            name = "Cannot Edit"
        })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await salesAClient.DeleteAsync($"/api/v1/erp/customers/{custA1.Id}")).StatusCode);
    }

    [Fact]
    public async Task GetCustomers_AsWarehouseManager_ReturnsShippingFieldsOnly()
    {
        await using var app = new ErpTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Shipping Co", "shipping-co");

        using var ownerClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var warehouseClient = app.CreateAuthorizedClient(tenantA.WarehouseToken);

        var createResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/customers", new
        {
            code = "KH-01",
            name = "Công ty Sao Việt",
            email = "secret-finance@saoviet.vn",
            phone = "0988777666",
            shippingAddress = "KCN Tân Bình, TP.HCM",
            segment = "VIP",
            externalRefId = "EXT-KH-01"
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = await createResp.Content.ReadFromJsonAsync<CustomerDto>();
        Assert.NotNull(created);

        // WarehouseManager receives only id, code, name, phone, shippingAddress
        var listJson = await warehouseClient.GetStringAsync("/api/v1/erp/customers");
        using (var doc = JsonDocument.Parse(listJson))
        {
            var element = Assert.Single(doc.RootElement.EnumerateArray());
            var propertyNames = element.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray();
            Assert.Equal(["code", "id", "name", "phone", "shippingAddress"], propertyNames);
            Assert.Equal("KH-01", element.GetProperty("code").GetString());
            Assert.Equal("0988777666", element.GetProperty("phone").GetString());
            Assert.Equal("KCN Tân Bình, TP.HCM", element.GetProperty("shippingAddress").GetString());
        }

        var singleJson = await warehouseClient.GetStringAsync($"/api/v1/erp/customers/{created.Id}");
        using (var singleDoc = JsonDocument.Parse(singleJson))
        {
            var propertyNames = singleDoc.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray();
            Assert.Equal(["code", "id", "name", "phone", "shippingAddress"], propertyNames);
        }

        // WarehouseManager cannot create or edit customers
        var whCreate = await warehouseClient.PostAsJsonAsync("/api/v1/erp/customers", new
        {
            code = "KH-WH",
            name = "Blocked"
        });
        Assert.Equal(HttpStatusCode.Forbidden, whCreate.StatusCode);
    }

    [Fact]
    public async Task SuppliersAndInventory_EnforceRolePermissionsAndDtoRedaction()
    {
        await using var app = new ErpTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Supply Co", "supply-co");

        using var ownerClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var accountantClient = app.CreateAuthorizedClient(tenantA.AccountantToken);
        using var warehouseClient = app.CreateAuthorizedClient(tenantA.WarehouseToken);
        using var salesClient = app.CreateAuthorizedClient(tenantA.SalesToken);

        // Suppliers: WarehouseManager & Owner CRUD; Accountant read-only; SalesStaff blocked completely
        var createSupplierResp = await warehouseClient.PostAsJsonAsync("/api/v1/erp/suppliers", new
        {
            code = "NCC-01",
            name = "Công ty Thép Miền Nam",
            email = "sales@thep.vn",
            phone = "0281234567",
            paymentTermsDays = 30
        });
        Assert.Equal(HttpStatusCode.Created, createSupplierResp.StatusCode);
        var supplier = await createSupplierResp.Content.ReadFromJsonAsync<SupplierDto>();
        Assert.NotNull(supplier);

        Assert.Equal(HttpStatusCode.OK, (await accountantClient.GetAsync("/api/v1/erp/suppliers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await accountantClient.PostAsJsonAsync("/api/v1/erp/suppliers", new
        {
            code = "NCC-ACC",
            name = "Blocked",
            paymentTermsDays = 15
        })).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await salesClient.GetAsync("/api/v1/erp/suppliers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await salesClient.GetAsync($"/api/v1/erp/suppliers/{supplier.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await salesClient.PostAsJsonAsync("/api/v1/erp/suppliers", new
        {
            code = "NCC-SALES",
            name = "Blocked",
            paymentTermsDays = 15
        })).StatusCode);

        // Inventory: Seed product by Owner, adjust stock as WarehouseManager, verify SalesStaff sees qtyAvailable only
        var productResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/products", new
        {
            sku = "INV-01",
            name = "Bạc đạn SKF",
            unit = "Cái",
            costPrice = 75_000m,
            salePrice = 110_000m
        });
        Assert.Equal(HttpStatusCode.Created, productResp.StatusCode);
        var product = await productResp.Content.ReadFromJsonAsync<ProductFinancialDto>();
        Assert.NotNull(product);

        var warehouses = await warehouseClient.GetFromJsonAsync<List<WarehouseDto>>("/api/v1/erp/warehouses");
        Assert.NotNull(warehouses);
        var mainWarehouse = Assert.Single(warehouses);

        // WarehouseManager cannot supply unitCost on ManualAdjust
        var forbiddenAdjust = await warehouseClient.PostAsJsonAsync("/api/v1/erp/inventory/adjustments", new
        {
            warehouseId = mainWarehouse.Id,
            productId = product.Id,
            qtyDelta = 25m,
            unitCost = 99_999m
        });
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenAdjust.StatusCode);

        // Valid ManualAdjust by WarehouseManager (+25)
        var adjustResp = await warehouseClient.PostAsJsonAsync("/api/v1/erp/inventory/adjustments", new
        {
            warehouseId = mainWarehouse.Id,
            productId = product.Id,
            qtyDelta = 25m
        });
        Assert.Equal(HttpStatusCode.OK, adjustResp.StatusCode);
        var balance = await adjustResp.Content.ReadFromJsonAsync<InventoryBalanceDto>();
        Assert.NotNull(balance);
        Assert.Equal(25m, balance.QtyOnHand);
        Assert.Equal(0m, balance.QtyReserved);
        Assert.Equal(25m, balance.QtyAvailable);

        // Negative stock adjustment rejected with 409 Conflict
        var negativeAdjust = await warehouseClient.PostAsJsonAsync("/api/v1/erp/inventory/adjustments", new
        {
            warehouseId = mainWarehouse.Id,
            productId = product.Id,
            qtyDelta = -30m
        });
        Assert.Equal(HttpStatusCode.Conflict, negativeAdjust.StatusCode);

        // SalesStaff sees ONLY qtyAvailable (omits qtyOnHand and qtyReserved)
        var salesInvJson = await salesClient.GetStringAsync("/api/v1/erp/inventory");
        Assert.DoesNotContain("qtyOnHand", salesInvJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("qtyReserved", salesInvJson, StringComparison.OrdinalIgnoreCase);
        var salesAvailability = JsonSerializer.Deserialize<List<InventoryAvailabilityDto>>(salesInvJson, JsonWebOptions);
        Assert.NotNull(salesAvailability);
        Assert.Single(salesAvailability);
        Assert.Equal(25m, salesAvailability[0].QtyAvailable);

        // SalesStaff blocked from inventory transactions and manual adjustments
        Assert.Equal(HttpStatusCode.Forbidden, (await salesClient.GetAsync("/api/v1/erp/inventory/transactions")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await salesClient.PostAsJsonAsync("/api/v1/erp/inventory/adjustments", new
        {
            warehouseId = mainWarehouse.Id,
            productId = product.Id,
            qtyDelta = 5m
        })).StatusCode);

        // WarehouseManager sees transactions WITHOUT unitCost; Owner/Accountant see unitCost
        var whTxnJson = await warehouseClient.GetStringAsync("/api/v1/erp/inventory/transactions");
        Assert.DoesNotContain("unitCost", whTxnJson, StringComparison.OrdinalIgnoreCase);

        var ownerTxnJson = await ownerClient.GetStringAsync("/api/v1/erp/inventory/transactions");
        Assert.Contains("unitCost", ownerTxnJson, StringComparison.Ordinal);
        var ownerTxns = JsonSerializer.Deserialize<List<InventoryTransactionFinancialDto>>(ownerTxnJson, JsonWebOptions);
        Assert.NotNull(ownerTxns);
        Assert.Single(ownerTxns);
        Assert.Equal(75_000m, ownerTxns[0].UnitCost);
    }

    [Fact]
    public async Task CreateAndListContracts_EnforcesTenantIsolationAndBlocksWarehouseAndSales()
    {
        await using var app = new ErpTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Contract Alpha", "contract-alpha");
        var tenantB = await app.BootstrapTenantWithAllRolesAsync("Contract Beta", "contract-beta");

        using var ownerAClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var accAClient = app.CreateAuthorizedClient(tenantA.AccountantToken);
        using var whAClient = app.CreateAuthorizedClient(tenantA.WarehouseToken);
        using var salesAClient = app.CreateAuthorizedClient(tenantA.SalesToken);
        using var ownerBClient = app.CreateAuthorizedClient(tenantB.OwnerToken);

        var linkedDocId = Guid.NewGuid();

        var createA1Resp = await ownerAClient.PostAsJsonAsync("/api/v1/erp/contracts", new
        {
            contractNo = "HD-2026-001",
            title = "Hợp đồng cung cấp thiết bị 2026",
            counterpartyType = CounterpartyTypes.Customer,
            counterpartyName = "Công ty Đông Á",
            counterpartyEmail = "legal@donga.vn",
            startDate = "2026-01-01",
            endDate = "2026-12-31",
            contractValue = 500_000_000m,
            status = ContractStatuses.Active,
            documentId = (Guid?)null
        });
        Assert.Equal(HttpStatusCode.Created, createA1Resp.StatusCode);

        var createA2Resp = await accAClient.PostAsJsonAsync("/api/v1/erp/contracts", new
        {
            contractNo = "HD-2026-002",
            title = "Hợp đồng nguyên tắc NCC",
            counterpartyType = CounterpartyTypes.Supplier,
            counterpartyName = "NCC Hoàng Gia",
            counterpartyEmail = "ap@hoanggia.vn",
            startDate = "2026-02-01",
            endDate = "2027-01-31",
            contractValue = 250_000_000m,
            status = ContractStatuses.Active,
            documentId = linkedDocId
        });
        Assert.Equal(HttpStatusCode.Created, createA2Resp.StatusCode);
        var contractA2 = await createA2Resp.Content.ReadFromJsonAsync<ContractDto>();
        Assert.NotNull(contractA2);
        Assert.Equal(linkedDocId, contractA2.DocumentId);

        var createB1Resp = await ownerBClient.PostAsJsonAsync("/api/v1/erp/contracts", new
        {
            contractNo = "HD-BETA-001",
            title = "Hợp đồng Tenant B",
            counterpartyType = CounterpartyTypes.Partner,
            counterpartyName = "Đối tác B",
            startDate = "2026-03-01",
            endDate = "2026-09-01",
            contractValue = 100_000_000m
        });
        Assert.Equal(HttpStatusCode.Created, createB1Resp.StatusCode);
        var contractB1 = await createB1Resp.Content.ReadFromJsonAsync<ContractDto>();
        Assert.NotNull(contractB1);

        // Tenant A Owner & Accountant see only Tenant A contracts
        var listA = await accAClient.GetFromJsonAsync<List<ContractDto>>("/api/v1/erp/contracts");
        Assert.NotNull(listA);
        Assert.Equal(2, listA.Count);
        Assert.All(listA, c => Assert.Equal(tenantA.TenantId, c.TenantId));
        Assert.Equal(HttpStatusCode.NotFound, (await ownerAClient.GetAsync($"/api/v1/erp/contracts/{contractB1.Id}")).StatusCode);

        // WarehouseManager & SalesStaff are completely blocked from contracts
        foreach (var blockedClient in new[] { whAClient, salesAClient })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await blockedClient.GetAsync("/api/v1/erp/contracts")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await blockedClient.GetAsync($"/api/v1/erp/contracts/{contractA2.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await blockedClient.PostAsJsonAsync("/api/v1/erp/contracts", new
            {
                contractNo = "HD-BLK",
                title = "Blocked",
                counterpartyType = CounterpartyTypes.Customer,
                counterpartyName = "Blocked",
                startDate = "2026-01-01",
                endDate = "2026-12-31",
                contractValue = 1m
            })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await blockedClient.PutAsJsonAsync($"/api/v1/erp/contracts/{contractA2.Id}", new
            {
                contractNo = "HD-2026-002",
                title = "Blocked",
                counterpartyType = CounterpartyTypes.Supplier,
                counterpartyName = "Blocked",
                startDate = "2026-02-01",
                endDate = "2027-01-31",
                contractValue = 1m,
                status = ContractStatuses.Active
            })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await blockedClient.DeleteAsync($"/api/v1/erp/contracts/{contractA2.Id}")).StatusCode);
        }
    }

    [Fact]
    public async Task ProvisionTenant_SeedsDefaultWarehouseViaHook()
    {
        await using var app = new ErpTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Kho A Co", "kho-a");
        var tenantB = await app.BootstrapTenantWithAllRolesAsync("Kho B Co", "kho-b");

        using var ownerAClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var ownerBClient = app.CreateAuthorizedClient(tenantB.OwnerToken);

        var warehousesA = await ownerAClient.GetFromJsonAsync<List<WarehouseDto>>("/api/v1/erp/warehouses");
        Assert.NotNull(warehousesA);
        var defaultA = Assert.Single(warehousesA);
        Assert.Equal(tenantA.TenantId, defaultA.TenantId);
        Assert.Equal("MAIN", defaultA.Code);
        Assert.Equal("Kho chính", defaultA.Name);
        Assert.True(defaultA.IsDefault);

        var warehousesB = await ownerBClient.GetFromJsonAsync<List<WarehouseDto>>("/api/v1/erp/warehouses");
        Assert.NotNull(warehousesB);
        var defaultB = Assert.Single(warehousesB);
        Assert.Equal(tenantB.TenantId, defaultB.TenantId);
        Assert.Equal("MAIN", defaultB.Code);
        Assert.Equal("Kho chính", defaultB.Name);
        Assert.True(defaultB.IsDefault);
        Assert.NotEqual(defaultA.Id, defaultB.Id);
    }

    [Fact]
    public async Task ErpDbContext_GlobalQueryFilter_AndTransactionGuard_IsolateTenants()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var tenantContext = new MutableTenantContext();
        var options = new DbContextOptionsBuilder<ErpDbContext>()
            .UseSqlite(connection)
            .Options;

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();

        await using (var db = new ErpDbContext(options, tenantContext))
        {
            await db.Database.EnsureCreatedAsync();

            var whA = new Warehouse { TenantId = tenantA, Code = "MAIN", Name = "Kho A", IsDefault = true };
            var whB = new Warehouse { TenantId = tenantB, Code = "MAIN", Name = "Kho B", IsDefault = true };
            var prodA = new Product { TenantId = tenantA, Sku = "A1", Name = "Prod A", Unit = "Cái", CostPrice = 10, SalePrice = 20 };
            var prodB = new Product { TenantId = tenantB, Sku = "B1", Name = "Prod B", Unit = "Cái", CostPrice = 10, SalePrice = 20 };

            db.Warehouses.AddRange(whA, whB);
            db.Products.AddRange(prodA, prodB);
            db.InventoryBalances.AddRange(
                new InventoryBalance { TenantId = tenantA, WarehouseId = whA.Id, ProductId = prodA.Id, QtyOnHand = 5, QtyReserved = 1 },
                new InventoryBalance { TenantId = tenantB, WarehouseId = whB.Id, ProductId = prodB.Id, QtyOnHand = 9, QtyReserved = 0 });
            db.InventoryTransactions.AddRange(
                new InventoryTransaction { TenantId = tenantA, WarehouseId = whA.Id, ProductId = prodA.Id, TxnType = InventoryTxnTypes.Adjust, QtyDelta = 5, UnitCost = 10, RefType = InventoryRefTypes.ManualAdjust },
                new InventoryTransaction { TenantId = tenantB, WarehouseId = whB.Id, ProductId = prodB.Id, TxnType = InventoryTxnTypes.Adjust, QtyDelta = 9, UnitCost = 10, RefType = InventoryRefTypes.ManualAdjust });
            db.Customers.AddRange(
                new Customer { TenantId = tenantA, Code = "CA", Name = "Cust A" },
                new Customer { TenantId = tenantB, Code = "CB", Name = "Cust B" });
            db.Suppliers.AddRange(
                new Supplier { TenantId = tenantA, Code = "SA", Name = "Supp A" },
                new Supplier { TenantId = tenantB, Code = "SB", Name = "Supp B" });
            db.Contracts.AddRange(
                new Contract { TenantId = tenantA, ContractNo = "HDA", Title = "C A", CounterpartyType = CounterpartyTypes.Customer, CounterpartyName = "Cust A", StartDate = new DateOnly(2026, 1, 1), EndDate = new DateOnly(2026, 12, 31), ContractValue = 100 },
                new Contract { TenantId = tenantB, ContractNo = "HDB", Title = "C B", CounterpartyType = CounterpartyTypes.Customer, CounterpartyName = "Cust B", StartDate = new DateOnly(2026, 1, 1), EndDate = new DateOnly(2026, 12, 31), ContractValue = 200 });

            await db.SaveChangesAsync();
        }

        await using (var db = new ErpDbContext(options, tenantContext))
        {
            // Unset TenantId -> returns 0 rows (fail-closed)
            tenantContext.Clear();
            Assert.Empty(await db.Warehouses.ToListAsync());
            Assert.Empty(await db.Products.ToListAsync());
            Assert.Empty(await db.InventoryBalances.ToListAsync());
            Assert.Empty(await db.InventoryTransactions.ToListAsync());
            Assert.Empty(await db.Customers.ToListAsync());
            Assert.Empty(await db.Suppliers.ToListAsync());
            Assert.Empty(await db.Contracts.ToListAsync());

            // Tenant A context -> only Tenant A
            tenantContext.SetContext(tenantA, Guid.NewGuid(), WorkspaceRoles.Owner);
            Assert.All(await db.Warehouses.ToListAsync(), x => Assert.Equal(tenantA, x.TenantId));
            Assert.Single(await db.Products.ToListAsync());
            Assert.Single(await db.InventoryBalances.ToListAsync());
            Assert.Single(await db.InventoryTransactions.ToListAsync());
            Assert.Single(await db.Customers.ToListAsync());
            Assert.Single(await db.Suppliers.ToListAsync());
            Assert.Single(await db.Contracts.ToListAsync());

            // Nested cross-tenant transaction guard
            await using var tx = await db.Database.BeginTransactionAsync();
            Assert.Equal(42, await db.ExecuteInTenantTransactionAsync(tenantA, _ => Task.FromResult(42)));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                db.ExecuteInTenantTransactionAsync(tenantB, _ => Task.FromResult(99)));
        }
    }

    [Fact]
    public void RlsPoliciesScript_EnablesAndForcesRlsOnAllErpCatalogTables()
    {
        var scriptPath = Path.Combine(GetRepoRoot(), "database", "scripts", "02_rls_policies.sql");
        Assert.True(File.Exists(scriptPath), $"Missing RLS policies script at {scriptPath}");

        var sql = File.ReadAllText(scriptPath);
        var erpTables = new[]
        {
            "warehouses",
            "products",
            "inventory_balances",
            "inventory_transactions",
            "customers",
            "suppliers",
            "contracts"
        };

        foreach (var table in erpTables)
        {
            Assert.Matches(new Regex($@"ALTER\s+TABLE\s+{table}\s+ENABLE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"ALTER\s+TABLE\s+{table}\s+FORCE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"CREATE\s+POLICY\s+\w+\s+ON\s+{table}\b", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"GRANT\s+SELECT\s*,\s*INSERT\s*,\s*UPDATE\s*,\s*DELETE\s+ON\b[^\n;]*\b{table}\b[^\n;]*\bTO\s+app_rw_role\s*;", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"REVOKE\s+ALL\s+ON\b[^\n;]*\b{table}\b[^\n;]*\bFROM\b[^\n;]*ai_connector", RegexOptions.IgnoreCase), sql);
        }

        Assert.Contains("NULLIF(current_setting('app.current_tenant_id', true), '')::uuid", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "PostgresDocker")]
    public async Task ForceRls_OnAllErpCatalogTables_IsolatesTenantsAndSeedsDefaultWarehouse()
    {
        var root = GetRepoRoot();
        var rolesSql = await File.ReadAllTextAsync(Path.Combine(root, "database", "scripts", "01_extensions_and_roles.sql"));
        var rlsSql = await File.ReadAllTextAsync(Path.Combine(root, "database", "scripts", "02_rls_policies.sql"));

        await using var postgres = new PostgreSqlBuilder()
            .WithImage("pgvector/pgvector:pg16")
            .Build();
        await postgres.StartAsync();

        var connString = postgres.GetConnectionString();
        await using (var setupConn = new NpgsqlConnection(connString))
        {
            await setupConn.OpenAsync();
            await using var cmd1 = new NpgsqlCommand(rolesSql, setupConn);
            await cmd1.ExecuteNonQueryAsync();
            await using var rolePassCmd = new NpgsqlCommand("ALTER ROLE app_rw_role WITH PASSWORD 'app_rw_test_pass';", setupConn);
            await rolePassCmd.ExecuteNonQueryAsync();
        }

        var tenantContext = new MutableTenantContext();
        var interceptor = new TenantSessionInterceptor(tenantContext);

        await using (var idDb = new IdentityDbContext(
            new DbContextOptionsBuilder<IdentityDbContext>().UseNpgsql(connString).AddInterceptors(interceptor).Options,
            tenantContext))
        {
            await idDb.Database.EnsureCreatedAsync();
        }

        await using (var erpDb = new ErpDbContext(
            new DbContextOptionsBuilder<ErpDbContext>().UseNpgsql(connString).AddInterceptors(interceptor).Options,
            tenantContext))
        {
            await erpDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
        }

        await using (var anomalyDb = new AnomalyAutomationDbContext(
            new DbContextOptionsBuilder<AnomalyAutomationDbContext>().UseNpgsql(connString).AddInterceptors(interceptor).Options,
            tenantContext))
        {
            await anomalyDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
        }

        await using (var rlsConn = new NpgsqlConnection(connString))
        {
            await rlsConn.OpenAsync();
            await using var cmd2 = new NpgsqlCommand(rlsSql, rlsConn);
            await cmd2.ExecuteNonQueryAsync();
        }

        var appRwConnString = new NpgsqlConnectionStringBuilder(connString)
        {
            Username = "app_rw_role",
            Password = "app_rw_test_pass"
        }.ConnectionString;

        await using var pgApp = new PostgresErpTestFactory(appRwConnString);
        var tenantA = await pgApp.BootstrapTenantWithAllRolesAsync("PG Alpha", "pg-alpha");
        var tenantB = await pgApp.BootstrapTenantWithAllRolesAsync("PG Beta", "pg-beta");

        using var ownerAClient = pgApp.CreateAuthorizedClient(tenantA.OwnerToken);
        using var ownerBClient = pgApp.CreateAuthorizedClient(tenantB.OwnerToken);

        var warehousesA = await ownerAClient.GetFromJsonAsync<List<WarehouseDto>>("/api/v1/erp/warehouses");
        Assert.NotNull(warehousesA);
        Assert.Single(warehousesA);
        Assert.Equal("MAIN", warehousesA[0].Code);

        var prodAResp = await ownerAClient.PostAsJsonAsync("/api/v1/erp/products", new
        {
            sku = "PG-A1",
            name = "PG Product A",
            unit = "Cái",
            costPrice = 100m,
            salePrice = 150m
        });
        Assert.Equal(HttpStatusCode.Created, prodAResp.StatusCode);

        var productsB = await ownerBClient.GetFromJsonAsync<List<ProductFinancialDto>>("/api/v1/erp/products");
        Assert.NotNull(productsB);
        Assert.Empty(productsB);
    }

    [Fact]
    public async Task ContractEndpoints_WhenStatusOrCounterpartyTypeIsNullOrOmitted_ReturnsBadRequestNot500()
    {
        await using var app = new ErpTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Contract Validation", "contract-val");
        using var ownerClient = app.CreateAuthorizedClient(tenantA.OwnerToken);

        // Create with omitted counterpartyType -> 400 INVALID_COUNTERPARTY_TYPE
        using var omittedCounterpartyCreate = new StringContent("""
            {
              "contractNo": "HD-NULL-01",
              "title": "Missing Counterparty",
              "counterpartyName": "Công ty X",
              "startDate": "2026-01-01",
              "endDate": "2026-12-31",
              "contractValue": 1000
            }
            """, Encoding.UTF8, "application/json");
        var respCreateOmitted = await ownerClient.PostAsync("/api/v1/erp/contracts", omittedCounterpartyCreate);
        Assert.Equal(HttpStatusCode.BadRequest, respCreateOmitted.StatusCode);
        var createOmittedJson = await respCreateOmitted.Content.ReadAsStringAsync();
        Assert.Contains("INVALID_COUNTERPARTY_TYPE", createOmittedJson, StringComparison.Ordinal);

        // Create with explicit null counterpartyType -> 400 INVALID_COUNTERPARTY_TYPE
        using var nullCounterpartyCreate = new StringContent("""
            {
              "contractNo": "HD-NULL-02",
              "title": "Null Counterparty",
              "counterpartyType": null,
              "counterpartyName": "Công ty X",
              "startDate": "2026-01-01",
              "endDate": "2026-12-31",
              "contractValue": 1000
            }
            """, Encoding.UTF8, "application/json");
        var respCreateNull = await ownerClient.PostAsync("/api/v1/erp/contracts", nullCounterpartyCreate);
        Assert.Equal(HttpStatusCode.BadRequest, respCreateNull.StatusCode);

        // Create valid contract to test PUT validation
        var validResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/contracts", new
        {
            contractNo = "HD-VALID-01",
            title = "Valid Contract",
            counterpartyType = CounterpartyTypes.Customer,
            counterpartyName = "Công ty Y",
            startDate = "2026-01-01",
            endDate = "2026-12-31",
            contractValue = 5000m
        });
        Assert.Equal(HttpStatusCode.Created, validResp.StatusCode);
        var contract = await validResp.Content.ReadFromJsonAsync<ContractDto>();
        Assert.NotNull(contract);

        // PUT with omitted status -> 400 INVALID_CONTRACT_STATUS (never 500)
        using var omittedStatusUpdate = new StringContent("""
            {
              "contractNo": "HD-VALID-01",
              "title": "Updated Title",
              "counterpartyType": "Customer",
              "counterpartyName": "Công ty Y",
              "startDate": "2026-01-01",
              "endDate": "2026-12-31",
              "contractValue": 5000
            }
            """, Encoding.UTF8, "application/json");
        var respPutOmittedStatus = await ownerClient.PutAsync($"/api/v1/erp/contracts/{contract.Id}", omittedStatusUpdate);
        Assert.Equal(HttpStatusCode.BadRequest, respPutOmittedStatus.StatusCode);
        Assert.Contains("INVALID_CONTRACT_STATUS", await respPutOmittedStatus.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // PUT with explicit null status -> 400 INVALID_CONTRACT_STATUS
        using var nullStatusUpdate = new StringContent("""
            {
              "contractNo": "HD-VALID-01",
              "title": "Updated Title",
              "counterpartyType": "Customer",
              "counterpartyName": "Công ty Y",
              "startDate": "2026-01-01",
              "endDate": "2026-12-31",
              "contractValue": 5000,
              "status": null
            }
            """, Encoding.UTF8, "application/json");
        var respPutNullStatus = await ownerClient.PutAsync($"/api/v1/erp/contracts/{contract.Id}", nullStatusUpdate);
        Assert.Equal(HttpStatusCode.BadRequest, respPutNullStatus.StatusCode);

        // PUT with explicit null counterpartyType -> 400 INVALID_COUNTERPARTY_TYPE
        using var nullCounterpartyUpdate = new StringContent("""
            {
              "contractNo": "HD-VALID-01",
              "title": "Updated Title",
              "counterpartyType": null,
              "counterpartyName": "Công ty Y",
              "startDate": "2026-01-01",
              "endDate": "2026-12-31",
              "contractValue": 5000,
              "status": "Active"
            }
            """, Encoding.UTF8, "application/json");
        var respPutNullCounterparty = await ownerClient.PutAsync($"/api/v1/erp/contracts/{contract.Id}", nullCounterpartyUpdate);
        Assert.Equal(HttpStatusCode.BadRequest, respPutNullCounterparty.StatusCode);
        Assert.Contains("INVALID_COUNTERPARTY_TYPE", await respPutNullCounterparty.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AdjustInventory_ConcurrentRequests_OnWalSqlite_PreservesAllUpdatesAndPreventsNegativeStock()
    {
        await using var app = new ErpTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Concurrency Co", "conc-co");

        using var ownerClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        var prodResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/products", new
        {
            sku = "CONC-01",
            name = "Sản phẩm đồng thời",
            unit = "Cái",
            costPrice = 50_000m,
            salePrice = 80_000m
        });
        Assert.Equal(HttpStatusCode.Created, prodResp.StatusCode);
        var product = (await prodResp.Content.ReadFromJsonAsync<ProductFinancialDto>())!;

        var warehouses = (await ownerClient.GetFromJsonAsync<List<WarehouseDto>>("/api/v1/erp/warehouses"))!;
        var mainWh = Assert.Single(warehouses);

        // 8 concurrent +10 adjustments starting from NO existing InventoryBalance row -> all 8 must succeed with final qty = 80
        var positiveTasks = Enumerable.Range(0, 8).Select(async _ =>
        {
            using var client = app.CreateAuthorizedClient(tenantA.WarehouseToken);
            return await client.PostAsJsonAsync("/api/v1/erp/inventory/adjustments", new
            {
                warehouseId = mainWh.Id,
                productId = product.Id,
                qtyDelta = 10m
            });
        }).ToArray();

        var positiveResponses = await Task.WhenAll(positiveTasks);
        Assert.All(positiveResponses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));

        var balancesAfterAdd = (await ownerClient.GetFromJsonAsync<List<InventoryBalanceDto>>("/api/v1/erp/inventory"))!;
        var balanceAfterAdd = Assert.Single(balancesAfterAdd);
        Assert.Equal(80m, balanceAfterAdd.QtyOnHand);

        // 2 concurrent -50 adjustments from qty 80 -> exactly 1 succeeds (leaving 30) and 1 fails with 409 Conflict (never negative)
        var deductTasks = Enumerable.Range(0, 2).Select(async _ =>
        {
            using var client = app.CreateAuthorizedClient(tenantA.WarehouseToken);
            return await client.PostAsJsonAsync("/api/v1/erp/inventory/adjustments", new
            {
                warehouseId = mainWh.Id,
                productId = product.Id,
                qtyDelta = -50m
            });
        }).ToArray();

        var deductResponses = await Task.WhenAll(deductTasks);
        Assert.Single(deductResponses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(deductResponses, r => r.StatusCode == HttpStatusCode.Conflict);

        var finalBalances = (await ownerClient.GetFromJsonAsync<List<InventoryBalanceDto>>("/api/v1/erp/inventory"))!;
        var finalBalance = Assert.Single(finalBalances);
        Assert.Equal(30m, finalBalance.QtyOnHand);

        var txns = (await ownerClient.GetFromJsonAsync<List<InventoryTransactionFinancialDto>>("/api/v1/erp/inventory/transactions"))!;
        Assert.Equal(9, txns.Count);
        Assert.Equal(30m, txns.Sum(t => t.QtyDelta));

        // Verify InventoryBalance.Version optimistic concurrency token rejects stale concurrent updates
        using var scope1 = app.Services.CreateScope();
        using var scope2 = app.Services.CreateScope();
        scope1.ServiceProvider.GetRequiredService<MutableTenantContext>().SetContext(tenantA.TenantId, Guid.NewGuid(), WorkspaceRoles.Owner);
        scope2.ServiceProvider.GetRequiredService<MutableTenantContext>().SetContext(tenantA.TenantId, Guid.NewGuid(), WorkspaceRoles.Owner);

        var db1 = scope1.ServiceProvider.GetRequiredService<ErpDbContext>();
        var db2 = scope2.ServiceProvider.GetRequiredService<ErpDbContext>();

        var b1 = await db1.InventoryBalances.SingleAsync(b => b.Id == finalBalance.Id);
        var b2 = await db2.InventoryBalances.SingleAsync(b => b.Id == finalBalance.Id);

        b1.QtyOnHand += 5m;
        b1.Version += 1L;
        await db1.SaveChangesAsync();

        b2.QtyOnHand += 7m;
        b2.Version += 1L;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db2.SaveChangesAsync());
    }

    [Fact]
    public async Task CreateProduct_ConcurrentDuplicateSku_ReturnsOneCreatedAndOneConflict()
    {
        await using var app = new ErpTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Dup Race Co", "dup-race");

        var createProductTasks = Enumerable.Range(0, 4).Select(async _ =>
        {
            using var client = app.CreateAuthorizedClient(tenantA.OwnerToken);
            return await client.PostAsJsonAsync("/api/v1/erp/products", new
            {
                sku = "RACE-SKU-01",
                name = "Concurrent SKU",
                unit = "Cái",
                costPrice = 10_000m,
                salePrice = 20_000m
            });
        }).ToArray();

        var productResponses = await Task.WhenAll(createProductTasks);
        Assert.Single(productResponses, r => r.StatusCode == HttpStatusCode.Created);
        Assert.Equal(3, productResponses.Count(r => r.StatusCode == HttpStatusCode.Conflict));

        var createContractTasks = Enumerable.Range(0, 4).Select(async _ =>
        {
            using var client = app.CreateAuthorizedClient(tenantA.OwnerToken);
            return await client.PostAsJsonAsync("/api/v1/erp/contracts", new
            {
                contractNo = "HD-RACE-01",
                title = "Concurrent Contract",
                counterpartyType = CounterpartyTypes.Customer,
                counterpartyName = "Khách hàng Race",
                startDate = "2026-01-01",
                endDate = "2026-12-31",
                contractValue = 100_000m
            });
        }).ToArray();

        var contractResponses = await Task.WhenAll(createContractTasks);
        Assert.Single(contractResponses, r => r.StatusCode == HttpStatusCode.Created);
        Assert.Equal(3, contractResponses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
    }

    private static readonly JsonSerializerOptions JsonWebOptions = new(JsonSerializerDefaults.Web);

    private sealed record TenantRoleBundle(
        Guid TenantId,
        string OwnerToken,
        string AccountantToken,
        string WarehouseToken,
        string SalesToken);

    private abstract class ErpWebFactoryBase : WebApplicationFactory<Program>
    {
        private string? _adminToken;

        public HttpClient CreateAuthorizedClient(string accessToken)
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            return client;
        }

        public async Task<TenantRoleBundle> BootstrapTenantWithAllRolesAsync(string name, string slug)
        {
            _adminToken ??= await EnsureAdminTokenAsync();

            using var adminClient = CreateAuthorizedClient(_adminToken);
            var ownerEmail = $"owner@{slug}.vn";
            var provisionResp = await adminClient.PostAsJsonAsync("/api/v1/admin/tenants", new
            {
                name,
                slug,
                plan = "Pro",
                timezone = "Asia/Ho_Chi_Minh",
                currencyCode = "VND",
                replyToEmail = $"reply@{slug}.vn",
                monthlyTokenQuota = 1_000_000L,
                ownerEmail,
                warehousePrMaxQtyLimit = 50
            });
            provisionResp.EnsureSuccessStatusCode();
            var provisioned = (await provisionResp.Content.ReadFromJsonAsync<ProvisionTenantResponse>())!;

            using var anonClient = CreateClient();
            var ownerAuth = await AcceptInvitationAsync(anonClient, provisioned.OwnerInvitation.InviteToken, "Owner User");
            using var ownerClient = CreateAuthorizedClient(ownerAuth.AccessToken);

            var accToken = await InviteAndAcceptAsync(ownerClient, anonClient, $"acc@{slug}.vn", WorkspaceRoles.Accountant, "Accountant User");
            var whToken = await InviteAndAcceptAsync(ownerClient, anonClient, $"wh@{slug}.vn", WorkspaceRoles.WarehouseManager, "Warehouse User");
            var salesToken = await InviteAndAcceptAsync(ownerClient, anonClient, $"sales@{slug}.vn", WorkspaceRoles.SalesStaff, "Sales User");

            return new TenantRoleBundle(
                provisioned.Tenant.Id,
                ownerAuth.AccessToken,
                accToken,
                whToken,
                salesToken);
        }

        private async Task<string> EnsureAdminTokenAsync()
        {
            const string adminEmail = "erp-platform-admin@sme.local";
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
            return (await loginResp.Content.ReadFromJsonAsync<AuthResponse>())!.AccessToken;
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
            var invite = (await inviteResp.Content.ReadFromJsonAsync<InviteMemberResponse>())!;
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
            return (await resp.Content.ReadFromJsonAsync<AuthResponse>())!;
        }
    }

    private sealed class ErpTestFactory : ErpWebFactoryBase
    {
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"sme_erp_test_{Guid.NewGuid():N}.db");
        private readonly string _connectionString;

        public ErpTestFactory()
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

    private sealed class PostgresErpTestFactory : ErpWebFactoryBase
    {
        private readonly string _connectionString;

        public PostgresErpTestFactory(string connectionString)
        {
            _connectionString = connectionString;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:Provider"] = "Npgsql",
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
    }
}

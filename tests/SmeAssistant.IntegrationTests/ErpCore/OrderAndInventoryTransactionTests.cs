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
using Npgsql;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.ErpCore.Contracts;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.ErpCore.Services;
using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.Modules.IdentityTenancy.Domain;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Persistence;
using SmeAssistant.SharedKernel.Tenancy;
using Testcontainers.PostgreSql;

namespace SmeAssistant.IntegrationTests.ErpCore;

public sealed class OrderAndInventoryTransactionTests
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
    public async Task ConfirmBuiltInOrder_SnapshotsUnitCost_DeductsStock_AndCreatesUnpaidInvoice()
    {
        await using var app = new TransactionTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("BuiltIn Alpha", "builtin-alpha");

        using var ownerClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var warehouseClient = app.CreateAuthorizedClient(tenantA.WarehouseToken);
        using var salesClient = app.CreateAuthorizedClient(tenantA.Sales1Token);

        var (warehouse, product, customer) = await SeedCatalogAsync(ownerClient, warehouseClient, sku: "SKU-SO-01", costPrice: 100_000m, salePrice: 160_000m, initialQty: 20m);

        // SalesStaff creates a BuiltInErp draft order for qty 4 (at draft time costPrice is 100_000)
        var draftResp = await salesClient.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            orderNo = "SO-2026-001",
            customerId = customer.Id,
            warehouseId = warehouse.Id,
            orderDate = "2026-12-02",
            discountAmount = 40_000m,
            taxAmount = 60_000m,
            items = new[]
            {
                new { productId = product.Id, qty = 4m, unitPrice = 160_000m }
            }
        });
        Assert.Equal(HttpStatusCode.Created, draftResp.StatusCode);
        var draft = (await draftResp.Content.ReadFromJsonAsync<OrderSalesRepDto>())!;
        Assert.Equal(SalesOrderStatuses.Draft, draft.Status);
        Assert.Equal(640_000m, draft.Subtotal);
        Assert.Equal(660_000m, draft.TotalAmount);

        // Owner updates product costPrice from 100_000 -> 115_000 BEFORE confirmation to prove snapshot happens at Confirm time
        var updateCostResp = await ownerClient.PutAsJsonAsync($"/api/v1/erp/products/{product.Id}", new
        {
            sku = product.Sku,
            name = product.Name,
            category = product.Category,
            unit = product.Unit,
            costPrice = 115_000m,
            salePrice = 160_000m,
            reorderPoint = product.ReorderPoint,
            leadTimeDays = product.LeadTimeDays,
            isActive = true
        });
        Assert.Equal(HttpStatusCode.OK, updateCostResp.StatusCode);

        // Confirm order
        var confirmResp = await salesClient.PostAsync($"/api/v1/erp/orders/{draft.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.OK, confirmResp.StatusCode);

        // Owner inspects full OrderFinancialDto: unit_cost = 115_000, total_cost = 460_000, linked Unpaid invoice
        var ownerOrder = (await ownerClient.GetFromJsonAsync<OrderFinancialDto>($"/api/v1/erp/orders/{draft.Id}"))!;
        Assert.Equal(SalesOrderStatuses.Confirmed, ownerOrder.Status);
        Assert.Equal(OrderOrigins.BuiltInErp, ownerOrder.Origin);
        Assert.Equal(460_000m, ownerOrder.TotalCost);
        var line = Assert.Single(ownerOrder.Items);
        Assert.Equal(115_000m, line.UnitCost);
        Assert.NotNull(ownerOrder.InvoiceId);

        // Inventory deducted: 20 -> 16, and OUT inventory transaction recorded
        var balances = (await ownerClient.GetFromJsonAsync<List<InventoryBalanceDto>>("/api/v1/erp/inventory"))!;
        var balance = Assert.Single(balances);
        Assert.Equal(16m, balance.QtyOnHand);

        var txns = (await ownerClient.GetFromJsonAsync<List<InventoryTransactionFinancialDto>>("/api/v1/erp/inventory/transactions"))!;
        var outTxn = Assert.Single(txns, t => t.RefType == InventoryRefTypes.SalesOrder && t.RefId == draft.Id);
        Assert.Equal(InventoryTxnTypes.Out, outTxn.TxnType);
        Assert.Equal(-4m, outTxn.QtyDelta);
        Assert.Equal(115_000m, outTxn.UnitCost);

        // Auto-created Invoice: Unpaid, BuiltInErp, issueDate == orderDate, dueDate == +15 days, totalAmount == order.TotalAmount, paidAmount == 0
        var invoice = (await ownerClient.GetFromJsonAsync<InvoiceDto>($"/api/v1/erp/invoices/{ownerOrder.InvoiceId}"))!;
        Assert.Equal(InvoiceStatuses.Unpaid, invoice.Status);
        Assert.Equal(OrderOrigins.BuiltInErp, invoice.Origin);
        Assert.Equal(new DateOnly(2026, 12, 2), invoice.IssueDate);
        Assert.Equal(new DateOnly(2026, 12, 17), invoice.DueDate);
        Assert.Equal(660_000m, invoice.TotalAmount);
        Assert.Equal(0m, invoice.PaidAmount);
        Assert.Equal(draft.Id, invoice.SalesOrderId);

        // ExternalSync order MUST NEVER deduct stock or auto-create invoice
        var extDraftResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            orderNo = "EXT-SO-001",
            customerId = customer.Id,
            warehouseId = warehouse.Id,
            orderDate = "2026-12-02",
            origin = OrderOrigins.ExternalSync,
            externalRefId = "POS-9001",
            items = new[]
            {
                new { productId = product.Id, qty = 5m, unitPrice = 160_000m }
            }
        });
        Assert.Equal(HttpStatusCode.Created, extDraftResp.StatusCode);
        var extDraft = (await extDraftResp.Content.ReadFromJsonAsync<OrderFinancialDto>())!;

        var extConfirmResp = await ownerClient.PostAsync($"/api/v1/erp/orders/{extDraft.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.OK, extConfirmResp.StatusCode);
        var extConfirmed = (await extConfirmResp.Content.ReadFromJsonAsync<OrderFinancialDto>())!;
        Assert.Equal(SalesOrderStatuses.Confirmed, extConfirmed.Status);
        Assert.Null(extConfirmed.InvoiceId);

        var balancesAfterExt = (await ownerClient.GetFromJsonAsync<List<InventoryBalanceDto>>("/api/v1/erp/inventory"))!;
        Assert.Equal(16m, Assert.Single(balancesAfterExt).QtyOnHand);

        var invoicesAfterExt = (await ownerClient.GetFromJsonAsync<List<InvoiceDto>>("/api/v1/erp/invoices"))!;
        Assert.Single(invoicesAfterExt);
    }

    [Fact]
    public async Task CancelConfirmedOrder_RestoresStock_AndVoidsUnpaidInvoice()
    {
        await using var app = new TransactionTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Cancel Co", "cancel-co");

        using var ownerClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var accountantClient = app.CreateAuthorizedClient(tenantA.AccountantToken);
        using var warehouseClient = app.CreateAuthorizedClient(tenantA.WarehouseToken);
        using var salesClient = app.CreateAuthorizedClient(tenantA.Sales1Token);

        var (warehouse, product, customer) = await SeedCatalogAsync(ownerClient, warehouseClient, sku: "SKU-CAN-01", costPrice: 50_000m, salePrice: 90_000m, initialQty: 12m);

        // Order 1: confirm then cancel while invoice is Unpaid -> restores stock & voids invoice
        var order1Resp = await salesClient.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            orderNo = "SO-CAN-01",
            customerId = customer.Id,
            warehouseId = warehouse.Id,
            orderDate = "2026-12-02",
            items = new[] { new { productId = product.Id, qty = 5m } }
        });
        Assert.Equal(HttpStatusCode.Created, order1Resp.StatusCode);
        var order1 = (await order1Resp.Content.ReadFromJsonAsync<OrderSalesRepDto>())!;

        Assert.Equal(HttpStatusCode.OK, (await salesClient.PostAsync($"/api/v1/erp/orders/{order1.Id}/confirm", null)).StatusCode);

        var order1Financial = (await ownerClient.GetFromJsonAsync<OrderFinancialDto>($"/api/v1/erp/orders/{order1.Id}"))!;
        var invoice1Id = order1Financial.InvoiceId!.Value;

        var balanceMid = Assert.Single((await ownerClient.GetFromJsonAsync<List<InventoryBalanceDto>>("/api/v1/erp/inventory"))!);
        Assert.Equal(7m, balanceMid.QtyOnHand);

        var cancel1Resp = await salesClient.PostAsync($"/api/v1/erp/orders/{order1.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancel1Resp.StatusCode);

        var order1AfterCancel = (await ownerClient.GetFromJsonAsync<OrderFinancialDto>($"/api/v1/erp/orders/{order1.Id}"))!;
        Assert.Equal(SalesOrderStatuses.Cancelled, order1AfterCancel.Status);

        var balanceAfterCancel = Assert.Single((await ownerClient.GetFromJsonAsync<List<InventoryBalanceDto>>("/api/v1/erp/inventory"))!);
        Assert.Equal(12m, balanceAfterCancel.QtyOnHand);

        var txns = (await ownerClient.GetFromJsonAsync<List<InventoryTransactionFinancialDto>>("/api/v1/erp/inventory/transactions"))!;
        var restoreTxn = Assert.Single(txns, t => t.RefType == InventoryRefTypes.SalesOrder && t.RefId == order1.Id && t.TxnType == InventoryTxnTypes.In);
        Assert.Equal(5m, restoreTxn.QtyDelta);

        var invoice1AfterCancel = (await accountantClient.GetFromJsonAsync<InvoiceDto>($"/api/v1/erp/invoices/{invoice1Id}"))!;
        Assert.Equal(InvoiceStatuses.Cancelled, invoice1AfterCancel.Status);

        // Re-cancelling an already cancelled order is rejected (409 Conflict) and does NOT double-restore stock
        var doubleCancelResp = await salesClient.PostAsync($"/api/v1/erp/orders/{order1.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Conflict, doubleCancelResp.StatusCode);
        var balanceAfterDoubleCancel = Assert.Single((await ownerClient.GetFromJsonAsync<List<InventoryBalanceDto>>("/api/v1/erp/inventory"))!);
        Assert.Equal(12m, balanceAfterDoubleCancel.QtyOnHand);

        // Order 2: confirm, partially pay invoice, then attempt cancel -> MUST reject with 409 Conflict!
        var order2Resp = await salesClient.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            orderNo = "SO-CAN-02",
            customerId = customer.Id,
            warehouseId = warehouse.Id,
            orderDate = "2026-12-02",
            items = new[] { new { productId = product.Id, qty = 2m } }
        });
        var order2 = (await order2Resp.Content.ReadFromJsonAsync<OrderSalesRepDto>())!;
        Assert.Equal(HttpStatusCode.OK, (await salesClient.PostAsync($"/api/v1/erp/orders/{order2.Id}/confirm", null)).StatusCode);

        var order2Financial = (await ownerClient.GetFromJsonAsync<OrderFinancialDto>($"/api/v1/erp/orders/{order2.Id}"))!;
        var payResp = await accountantClient.PostAsJsonAsync($"/api/v1/erp/invoices/{order2Financial.InvoiceId}/payments", new
        {
            amount = 50_000m
        });
        Assert.Equal(HttpStatusCode.OK, payResp.StatusCode);

        var cancelPaidOrderResp = await salesClient.PostAsync($"/api/v1/erp/orders/{order2.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Conflict, cancelPaidOrderResp.StatusCode);
        Assert.Contains("INVOICE_ALREADY_PAID", await cancelPaidOrderResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var order2StillConfirmed = (await ownerClient.GetFromJsonAsync<OrderFinancialDto>($"/api/v1/erp/orders/{order2.Id}"))!;
        Assert.Equal(SalesOrderStatuses.Confirmed, order2StillConfirmed.Status);

        var balanceFinal = Assert.Single((await ownerClient.GetFromJsonAsync<List<InventoryBalanceDto>>("/api/v1/erp/inventory"))!);
        Assert.Equal(10m, balanceFinal.QtyOnHand);
    }

    [Fact]
    public async Task ConcurrentConfirmOrders_ForLast5Units_AllowsOneAndRejectsOversellWithoutNegativeStock()
    {
        await using var app = new TransactionTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Oversell Guard", "oversell-guard");

        using var ownerClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var warehouseClient = app.CreateAuthorizedClient(tenantA.WarehouseToken);
        using var sales1Client = app.CreateAuthorizedClient(tenantA.Sales1Token);
        using var sales2Client = app.CreateAuthorizedClient(tenantA.Sales2Token);

        var (warehouse, product, customer) = await SeedCatalogAsync(ownerClient, warehouseClient, sku: "LAST-5", costPrice: 40_000m, salePrice: 70_000m, initialQty: 5m);

        // Two different SalesStaff create Draft orders each requesting the last 5 units
        var draft1Resp = await sales1Client.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            orderNo = "SO-RACE-1",
            customerId = customer.Id,
            warehouseId = warehouse.Id,
            orderDate = "2026-12-02",
            items = new[] { new { productId = product.Id, qty = 5m } }
        });
        Assert.Equal(HttpStatusCode.Created, draft1Resp.StatusCode);
        var draft1 = (await draft1Resp.Content.ReadFromJsonAsync<OrderSalesRepDto>())!;

        var draft2Resp = await sales2Client.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            orderNo = "SO-RACE-2",
            customerId = customer.Id,
            warehouseId = warehouse.Id,
            orderDate = "2026-12-02",
            items = new[] { new { productId = product.Id, qty = 5m } }
        });
        Assert.Equal(HttpStatusCode.Created, draft2Resp.StatusCode);
        var draft2 = (await draft2Resp.Content.ReadFromJsonAsync<OrderSalesRepDto>())!;

        // Confirm both concurrently on real WAL-mode SQLite file DB
        var confirmTasks = new[]
        {
            Task.Run(async () =>
            {
                using var c = app.CreateAuthorizedClient(tenantA.Sales1Token);
                return await c.PostAsync($"/api/v1/erp/orders/{draft1.Id}/confirm", null);
            }),
            Task.Run(async () =>
            {
                using var c = app.CreateAuthorizedClient(tenantA.Sales2Token);
                return await c.PostAsync($"/api/v1/erp/orders/{draft2.Id}/confirm", null);
            })
        };

        var responses = await Task.WhenAll(confirmTasks);
        var winner = Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        var loser = Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.Contains("INSUFFICIENT_STOCK", await loser.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Stock must be 0 (never negative!)
        var balances = (await ownerClient.GetFromJsonAsync<List<InventoryBalanceDto>>("/api/v1/erp/inventory"))!;
        var finalBalance = Assert.Single(balances);
        Assert.Equal(0m, finalBalance.QtyOnHand);

        // Exactly 1 OUT transaction and 1 Unpaid invoice created
        var txns = (await ownerClient.GetFromJsonAsync<List<InventoryTransactionFinancialDto>>("/api/v1/erp/inventory/transactions"))!;
        var outTxns = txns.Where(t => t.RefType == InventoryRefTypes.SalesOrder && t.TxnType == InventoryTxnTypes.Out).ToList();
        Assert.Single(outTxns);
        Assert.Equal(-5m, outTxns[0].QtyDelta);

        var invoices = (await ownerClient.GetFromJsonAsync<List<InvoiceDto>>("/api/v1/erp/invoices"))!;
        var createdInvoice = Assert.Single(invoices);
        Assert.Equal(InvoiceStatuses.Unpaid, createdInvoice.Status);
        Assert.Equal(outTxns[0].RefId, createdInvoice.SalesOrderId);
    }

    [Fact]
    public async Task GetOrders_AsWarehouseManager_ReturnsFulfillmentDtoWithNoMonetaryFields()
    {
        await using var app = new TransactionTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Warehouse View Co", "wh-view-co");

        using var ownerClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var accountantClient = app.CreateAuthorizedClient(tenantA.AccountantToken);
        using var warehouseClient = app.CreateAuthorizedClient(tenantA.WarehouseToken);
        using var salesClient = app.CreateAuthorizedClient(tenantA.Sales1Token);

        var (warehouse, product, customer) = await SeedCatalogAsync(ownerClient, warehouseClient, sku: "WH-SKU-1", costPrice: 20_000m, salePrice: 35_000m, initialQty: 10m);

        var createResp = await salesClient.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            orderNo = "SO-WH-001",
            customerId = customer.Id,
            warehouseId = warehouse.Id,
            orderDate = "2026-12-02",
            discountAmount = 5_000m,
            taxAmount = 3_000m,
            items = new[] { new { productId = product.Id, qty = 3m, unitPrice = 35_000m } }
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var order = (await createResp.Content.ReadFromJsonAsync<OrderSalesRepDto>())!;
        Assert.Equal(HttpStatusCode.OK, (await salesClient.PostAsync($"/api/v1/erp/orders/{order.Id}/confirm", null)).StatusCode);

        // WarehouseManager list & get return OrderFulfillmentDto with ZERO monetary fields
        foreach (var path in new[] { "/api/v1/erp/orders", $"/api/v1/erp/orders/{order.Id}" })
        {
            var rawJson = await warehouseClient.GetStringAsync(path);
            AssertNoMonetaryFields(rawJson);

            using var doc = JsonDocument.Parse(rawJson);
            var orderEl = doc.RootElement.ValueKind == JsonValueKind.Array
                ? Assert.Single(doc.RootElement.EnumerateArray())
                : doc.RootElement;

            var propNames = orderEl.EnumerateObject().Select(p => p.Name).OrderBy(x => x).ToArray();
            Assert.Equal(["customerId", "customerName", "id", "items", "orderDate", "orderNo", "shippingAddress", "status", "warehouseId"], propNames);

            var itemEl = Assert.Single(orderEl.GetProperty("items").EnumerateArray());
            var itemProps = itemEl.EnumerateObject().Select(p => p.Name).OrderBy(x => x).ToArray();
            Assert.Equal(["productId", "productName", "qty", "sku"], itemProps);
        }

        // WarehouseManager CAN mark Confirmed -> Completed (and response still omits monetary fields)
        var completeResp = await warehouseClient.PostAsync($"/api/v1/erp/orders/{order.Id}/complete", null);
        Assert.Equal(HttpStatusCode.OK, completeResp.StatusCode);
        var completeJson = await completeResp.Content.ReadAsStringAsync();
        AssertNoMonetaryFields(completeJson);
        var completedFulfillment = JsonSerializer.Deserialize<OrderFulfillmentDto>(completeJson, JsonWebOptions)!;
        Assert.Equal(SalesOrderStatuses.Completed, completedFulfillment.Status);

        // WarehouseManager cannot create/confirm/cancel orders; Accountant cannot complete/create/confirm/cancel
        Assert.Equal(HttpStatusCode.Forbidden, (await warehouseClient.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            customerId = customer.Id,
            items = new[] { new { productId = product.Id, qty = 1m } }
        })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await warehouseClient.PostAsync($"/api/v1/erp/orders/{order.Id}/confirm", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await warehouseClient.PostAsync($"/api/v1/erp/orders/{order.Id}/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await accountantClient.PostAsync($"/api/v1/erp/orders/{order.Id}/complete", null)).StatusCode);
    }

    [Fact]
    public async Task GetOrders_AsSalesStaff_ReturnsOnlyOwnOrdersWithoutCostFields()
    {
        await using var app = new TransactionTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Sales Rep Co", "sales-rep-co");

        using var ownerClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var warehouseClient = app.CreateAuthorizedClient(tenantA.WarehouseToken);
        using var sales1Client = app.CreateAuthorizedClient(tenantA.Sales1Token);
        using var sales2Client = app.CreateAuthorizedClient(tenantA.Sales2Token);

        var (warehouse, product, customer) = await SeedCatalogAsync(ownerClient, warehouseClient, sku: "REP-SKU-1", costPrice: 30_000m, salePrice: 55_000m, initialQty: 20m);

        var order1Resp = await sales1Client.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            orderNo = "SO-REP1-001",
            customerId = customer.Id,
            warehouseId = warehouse.Id,
            orderDate = "2026-12-02",
            items = new[] { new { productId = product.Id, qty = 2m } }
        });
        Assert.Equal(HttpStatusCode.Created, order1Resp.StatusCode);
        var order1Json = await order1Resp.Content.ReadAsStringAsync();
        AssertNoCostFields(order1Json);
        var order1 = JsonSerializer.Deserialize<OrderSalesRepDto>(order1Json, JsonWebOptions)!;

        var order2Resp = await sales2Client.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            orderNo = "SO-REP2-001",
            customerId = customer.Id,
            warehouseId = warehouse.Id,
            orderDate = "2026-12-02",
            items = new[] { new { productId = product.Id, qty = 3m } }
        });
        Assert.Equal(HttpStatusCode.Created, order2Resp.StatusCode);
        var order2 = (await order2Resp.Content.ReadFromJsonAsync<OrderSalesRepDto>())!;

        // Sales1 sees ONLY Order 1 and NO unitCost/totalCost
        var sales1ListJson = await sales1Client.GetStringAsync("/api/v1/erp/orders");
        AssertNoCostFields(sales1ListJson);
        var sales1List = JsonSerializer.Deserialize<List<OrderSalesRepDto>>(sales1ListJson, JsonWebOptions)!;
        var singleOwn = Assert.Single(sales1List);
        Assert.Equal(order1.Id, singleOwn.Id);
        Assert.Equal(110_000m, singleOwn.TotalAmount);

        // Sales1 CANNOT view, confirm, complete, or cancel Sales2's order (403 Forbidden)
        Assert.Equal(HttpStatusCode.Forbidden, (await sales1Client.GetAsync($"/api/v1/erp/orders/{order2.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sales1Client.PostAsync($"/api/v1/erp/orders/{order2.Id}/confirm", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sales1Client.PostAsync($"/api/v1/erp/orders/{order2.Id}/complete", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sales1Client.PostAsync($"/api/v1/erp/orders/{order2.Id}/cancel", null)).StatusCode);

        // Sales1 CAN confirm & complete own order
        Assert.Equal(HttpStatusCode.OK, (await sales1Client.PostAsync($"/api/v1/erp/orders/{order1.Id}/confirm", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await sales1Client.PostAsync($"/api/v1/erp/orders/{order1.Id}/complete", null)).StatusCode);
    }

    [Fact]
    public async Task InvoicesEndpoints_BlockWarehouseManagerAndSalesStaff_AndAllowAccountantPayment()
    {
        await using var app = new TransactionTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Invoice Co", "invoice-co");

        using var ownerClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var accountantClient = app.CreateAuthorizedClient(tenantA.AccountantToken);
        using var warehouseClient = app.CreateAuthorizedClient(tenantA.WarehouseToken);
        using var salesClient = app.CreateAuthorizedClient(tenantA.Sales1Token);

        var (warehouse, product, customer) = await SeedCatalogAsync(ownerClient, warehouseClient, sku: "INV-SKU-1", costPrice: 40_000m, salePrice: 100_000m, initialQty: 10m);

        var orderResp = await salesClient.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            orderNo = "SO-INV-001",
            customerId = customer.Id,
            warehouseId = warehouse.Id,
            orderDate = "2026-12-02",
            items = new[] { new { productId = product.Id, qty = 3m } }
        });
        var order = (await orderResp.Content.ReadFromJsonAsync<OrderSalesRepDto>())!;
        Assert.Equal(HttpStatusCode.OK, (await salesClient.PostAsync($"/api/v1/erp/orders/{order.Id}/confirm", null)).StatusCode);

        var invoices = (await accountantClient.GetFromJsonAsync<List<InvoiceDto>>("/api/v1/erp/invoices"))!;
        var invoice = Assert.Single(invoices);
        Assert.Equal(300_000m, invoice.TotalAmount);
        Assert.Equal(0m, invoice.PaidAmount);
        Assert.Equal(InvoiceStatuses.Unpaid, invoice.Status);

        // WarehouseManager & SalesStaff MUST be blocked with 403 Forbidden
        foreach (var blocked in new[] { warehouseClient, salesClient })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await blocked.GetAsync("/api/v1/erp/invoices")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await blocked.GetAsync($"/api/v1/erp/invoices/{invoice.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await blocked.PostAsJsonAsync($"/api/v1/erp/invoices/{invoice.Id}/payments", new { amount = 100_000m })).StatusCode);
        }

        // Accountant records partial payment -> PartiallyPaid
        var pay1Resp = await accountantClient.PostAsJsonAsync($"/api/v1/erp/invoices/{invoice.Id}/payments", new { amount = 120_000m });
        Assert.Equal(HttpStatusCode.OK, pay1Resp.StatusCode);
        var afterPay1 = (await pay1Resp.Content.ReadFromJsonAsync<InvoiceDto>())!;
        Assert.Equal(120_000m, afterPay1.PaidAmount);
        Assert.Equal(180_000m, afterPay1.RemainingAmount);
        Assert.Equal(InvoiceStatuses.PartiallyPaid, afterPay1.Status);

        // Overpayment rejected -> 409 Conflict
        var overPayResp = await accountantClient.PostAsJsonAsync($"/api/v1/erp/invoices/{invoice.Id}/payments", new { amount = 200_000m });
        Assert.Equal(HttpStatusCode.Conflict, overPayResp.StatusCode);

        // Final payment -> Paid
        var pay2Resp = await accountantClient.PostAsJsonAsync($"/api/v1/erp/invoices/{invoice.Id}/payments", new { amount = 180_000m });
        Assert.Equal(HttpStatusCode.OK, pay2Resp.StatusCode);
        var afterPay2 = (await pay2Resp.Content.ReadFromJsonAsync<InvoiceDto>())!;
        Assert.Equal(300_000m, afterPay2.PaidAmount);
        Assert.Equal(0m, afterPay2.RemainingAmount);
        Assert.Equal(InvoiceStatuses.Paid, afterPay2.Status);

        // Further payment on Paid invoice -> 409 Conflict
        var payAfterPaid = await accountantClient.PostAsJsonAsync($"/api/v1/erp/invoices/{invoice.Id}/payments", new { amount = 1_000m });
        Assert.Equal(HttpStatusCode.Conflict, payAfterPaid.StatusCode);
    }

    [Fact]
    public async Task GoodsReceipt_FromApprovedPurchaseRequest_IncrementsStockAndMarksPrReceived()
    {
        await using var app = new TransactionTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Procure Co", "procure-co");

        using var ownerClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var accountantClient = app.CreateAuthorizedClient(tenantA.AccountantToken);
        using var warehouseClient = app.CreateAuthorizedClient(tenantA.WarehouseToken);
        using var salesClient = app.CreateAuthorizedClient(tenantA.Sales1Token);

        var (warehouse, product, _) = await SeedCatalogAsync(ownerClient, warehouseClient, sku: "PR-SKU-1", costPrice: 80_000m, salePrice: 130_000m, initialQty: 2m);

        var supplierResp = await warehouseClient.PostAsJsonAsync("/api/v1/erp/suppliers", new
        {
            code = "NCC-PR-01",
            name = "NCC Thiết Bị",
            paymentTermsDays = 30
        });
        Assert.Equal(HttpStatusCode.Created, supplierResp.StatusCode);
        var supplier = (await supplierResp.Content.ReadFromJsonAsync<SupplierDto>())!;

        // WarehouseManager cannot pass unitCost explicitly
        var forbiddenPr = await warehouseClient.PostAsJsonAsync("/api/v1/erp/purchase-requests", new
        {
            warehouseId = warehouse.Id,
            supplierId = supplier.Id,
            items = new[] { new { productId = product.Id, qtyRequested = 10m, unitCost = 99_000m } }
        });
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenPr.StatusCode);

        // WarehouseManager creates PR without unitCost -> receives PurchaseRequestOperationalDto omitting estimatedAmount/unitCost
        var prCreateResp = await warehouseClient.PostAsJsonAsync("/api/v1/erp/purchase-requests", new
        {
            requestNo = "PR-2026-001",
            warehouseId = warehouse.Id,
            supplierId = supplier.Id,
            source = PurchaseRequestSources.Manual,
            reason = "Low stock replenishment",
            items = new[] { new { productId = product.Id, qtyRequested = 10m } }
        });
        Assert.Equal(HttpStatusCode.Created, prCreateResp.StatusCode);
        var whPrJson = await prCreateResp.Content.ReadAsStringAsync();
        AssertNoCostOrEstimatedFields(whPrJson);
        var whPr = JsonSerializer.Deserialize<PurchaseRequestOperationalDto>(whPrJson, JsonWebOptions)!;
        Assert.Equal(PurchaseRequestStatuses.Draft, whPr.Status);
        Assert.Equal(10m, whPr.TotalQty);

        // Owner & Accountant see estimatedAmount (10 * 80_000 = 800_000) and unitCost (80_000)
        var accPr = (await accountantClient.GetFromJsonAsync<PurchaseRequestFinancialDto>($"/api/v1/erp/purchase-requests/{whPr.Id}"))!;
        Assert.Equal(800_000m, accPr.EstimatedAmount);
        Assert.Equal(80_000m, Assert.Single(accPr.Items).UnitCost);

        // SalesStaff forbidden; Accountant cannot write
        Assert.Equal(HttpStatusCode.Forbidden, (await salesClient.GetAsync("/api/v1/erp/purchase-requests")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await salesClient.GetAsync("/api/v1/erp/goods-receipts")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await accountantClient.PostAsync($"/api/v1/erp/purchase-requests/{whPr.Id}/approve", null)).StatusCode);

        // Draft PR cannot receive GoodsReceipt
        var draftReceiptResp = await warehouseClient.PostAsJsonAsync("/api/v1/erp/goods-receipts", new
        {
            purchaseRequestId = whPr.Id,
            items = new[] { new { productId = product.Id, qtyReceived = 4m } }
        });
        Assert.Equal(HttpStatusCode.Conflict, draftReceiptResp.StatusCode);

        // Owner approves PR (Draft -> Approved) and marks Ordered (Approved -> Ordered)
        Assert.Equal(HttpStatusCode.OK, (await ownerClient.PostAsync($"/api/v1/erp/purchase-requests/{whPr.Id}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ownerClient.PostAsync($"/api/v1/erp/purchase-requests/{whPr.Id}/mark-ordered", null)).StatusCode);

        // Partial GoodsReceipt #1: 4 units by WarehouseManager -> PR -> PartiallyReceived, stock 2 -> 6, unitCost hidden from WarehouseManager
        var receipt1Resp = await warehouseClient.PostAsJsonAsync("/api/v1/erp/goods-receipts", new
        {
            receiptNo = "GR-2026-001",
            purchaseRequestId = whPr.Id,
            notes = "Batch 1",
            items = new[] { new { productId = product.Id, qtyReceived = 4m } }
        });
        Assert.Equal(HttpStatusCode.Created, receipt1Resp.StatusCode);
        var receipt1WhJson = await receipt1Resp.Content.ReadAsStringAsync();
        AssertNoCostOrEstimatedFields(receipt1WhJson);
        var receipt1Op = JsonSerializer.Deserialize<GoodsReceiptOperationalDto>(receipt1WhJson, JsonWebOptions)!;

        var prAfterPartial = (await ownerClient.GetFromJsonAsync<PurchaseRequestFinancialDto>($"/api/v1/erp/purchase-requests/{whPr.Id}"))!;
        Assert.Equal(PurchaseRequestStatuses.PartiallyReceived, prAfterPartial.Status);
        Assert.Equal(4m, Assert.Single(prAfterPartial.Items).QtyReceived);

        // Over-receipt (7 more when only 6 remain) rejected with 409 Conflict
        var overReceiptResp = await warehouseClient.PostAsJsonAsync("/api/v1/erp/goods-receipts", new
        {
            purchaseRequestId = whPr.Id,
            items = new[] { new { productId = product.Id, qtyReceived = 7m } }
        });
        Assert.Equal(HttpStatusCode.Conflict, overReceiptResp.StatusCode);

        // Partial GoodsReceipt #2: remaining 6 units -> PR -> Received, stock 6 -> 12
        var receipt2Resp = await warehouseClient.PostAsJsonAsync("/api/v1/erp/goods-receipts", new
        {
            receiptNo = "GR-2026-002",
            purchaseRequestId = whPr.Id,
            notes = "Batch 2",
            items = new[] { new { productId = product.Id, qtyReceived = 6m } }
        });
        Assert.Equal(HttpStatusCode.Created, receipt2Resp.StatusCode);

        var prAfterFull = (await ownerClient.GetFromJsonAsync<PurchaseRequestFinancialDto>($"/api/v1/erp/purchase-requests/{whPr.Id}"))!;
        Assert.Equal(PurchaseRequestStatuses.Received, prAfterFull.Status);
        Assert.Equal(10m, Assert.Single(prAfterFull.Items).QtyReceived);

        var balanceFinal = Assert.Single((await ownerClient.GetFromJsonAsync<List<InventoryBalanceDto>>("/api/v1/erp/inventory"))!);
        Assert.Equal(12m, balanceFinal.QtyOnHand);

        // Accountant read-only GET on GoodsReceipts includes unitCost; WarehouseManager GET omits unitCost
        var accReceipts = (await accountantClient.GetFromJsonAsync<List<GoodsReceiptDto>>("/api/v1/erp/goods-receipts"))!;
        Assert.Equal(2, accReceipts.Count);
        Assert.All(accReceipts, r => Assert.Equal(80_000m, Assert.Single(r.Items).UnitCost));

        var whReceiptsJson = await warehouseClient.GetStringAsync("/api/v1/erp/goods-receipts");
        AssertNoCostOrEstimatedFields(whReceiptsJson);

        var txns = (await ownerClient.GetFromJsonAsync<List<InventoryTransactionFinancialDto>>("/api/v1/erp/inventory/transactions"))!;
        var receiptTxns = txns.Where(t => t.RefType == InventoryRefTypes.GoodsReceipt).ToList();
        Assert.Equal(2, receiptTxns.Count);
        Assert.Equal(10m, receiptTxns.Sum(t => t.QtyDelta));
        Assert.Contains(receiptTxns, t => t.RefId == receipt1Op.Id && t.TxnType == InventoryTxnTypes.In && t.QtyDelta == 4m);

        // Direct service invocation check for Task 12 CreatePurchaseRequestHandler reuse
        using var scope = app.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<MutableTenantContext>()
            .SetContext(tenantA.TenantId, tenantA.OwnerUserId, WorkspaceRoles.Owner);
        var procurement = scope.ServiceProvider.GetRequiredService<IProcurementService>();
        var aiPrResult = await procurement.CreatePurchaseRequestAsync(new CreatePurchaseRequestCommand(
            warehouse.Id,
            supplier.Id,
            [new CreatePurchaseRequestItemCommand(product.Id, 5m)],
            Source: PurchaseRequestSources.AiProposal,
            Reason: "AI anomaly replenishment",
            AutoApprove: true));
        Assert.True(aiPrResult.IsSuccess);
        var aiPr = Assert.IsType<PurchaseRequestFinancialDto>(aiPrResult.Value);
        Assert.Equal(PurchaseRequestStatuses.Approved, aiPr.Status);
        Assert.Equal(PurchaseRequestSources.AiProposal, aiPr.Source);
        Assert.Equal(400_000m, aiPr.EstimatedAmount);
    }

    [Fact]
    public async Task PurchaseRequest_HttpCannotInjectAutoApprove_AndWarehouseManagerEscalatesAboveLimit()
    {
        await using var app = new TransactionTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("PR Limit Alpha", "pr-limit-alpha");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        using var warehouseClient = app.CreateAuthorizedClient(tenant.WarehouseToken);

        var (warehouse, product, _) = await SeedCatalogAsync(
            ownerClient, warehouseClient, sku: "PRL-SKU-1", costPrice: 50_000m, salePrice: 90_000m, initialQty: 10m);

        var supplierResp = await warehouseClient.PostAsJsonAsync("/api/v1/erp/suppliers", new
        {
            code = "NCC-PRL-01",
            name = "NCC PRL",
            paymentTermsDays = 30
        });
        supplierResp.EnsureSuccessStatusCode();
        var supplier = (await supplierResp.Content.ReadFromJsonAsync<SupplierDto>())!;

        // 1. WarehouseManager attempts to inject autoApprove=true and source=AiProposal over HTTP -> ignored; created as Draft + Manual
        var injectResp = await warehouseClient.PostAsJsonAsync("/api/v1/erp/purchase-requests", new
        {
            requestNo = "PR-INJECT-01",
            warehouseId = warehouse.Id,
            supplierId = supplier.Id,
            source = PurchaseRequestSources.AiProposal,
            autoApprove = true,
            reason = "Attempted self-approval bypass",
            items = new[] { new { productId = product.Id, qtyRequested = 80m } }
        });
        Assert.Equal(HttpStatusCode.Created, injectResp.StatusCode);
        var injectedPr = (await injectResp.Content.ReadFromJsonAsync<PurchaseRequestOperationalDto>(JsonWebOptions))!;
        Assert.Equal(PurchaseRequestStatuses.Draft, injectedPr.Status);
        Assert.Equal(PurchaseRequestSources.Manual, injectedPr.Source);

        // 2. WarehouseManager cannot approve PR exceeding tenant warehouse_pr_max_qty_limit (50) -> 403 APPROVAL_ESCALATED_TO_OWNER
        var whEscalateResp = await warehouseClient.PostAsync($"/api/v1/erp/purchase-requests/{injectedPr.Id}/approve", null);
        Assert.Equal(HttpStatusCode.Forbidden, whEscalateResp.StatusCode);
        var escalateBody = await whEscalateResp.Content.ReadAsStringAsync();
        Assert.Contains("APPROVAL_ESCALATED_TO_OWNER", escalateBody, StringComparison.Ordinal);

        // 3. Owner CAN approve the escalated PR
        var ownerApproveResp = await ownerClient.PostAsync($"/api/v1/erp/purchase-requests/{injectedPr.Id}/approve", null);
        Assert.Equal(HttpStatusCode.OK, ownerApproveResp.StatusCode);
        var approvedPr = (await ownerApproveResp.Content.ReadFromJsonAsync<PurchaseRequestFinancialDto>(JsonWebOptions))!;
        Assert.Equal(PurchaseRequestStatuses.Approved, approvedPr.Status);

        // 4. WarehouseManager CAN approve a PR within warehouse_pr_max_qty_limit (40 <= 50)
        var smallPrResp = await warehouseClient.PostAsJsonAsync("/api/v1/erp/purchase-requests", new
        {
            requestNo = "PR-SMALL-01",
            warehouseId = warehouse.Id,
            supplierId = supplier.Id,
            items = new[] { new { productId = product.Id, qtyRequested = 40m } }
        });
        Assert.Equal(HttpStatusCode.Created, smallPrResp.StatusCode);
        var smallPr = (await smallPrResp.Content.ReadFromJsonAsync<PurchaseRequestOperationalDto>(JsonWebOptions))!;

        var whApproveSmallResp = await warehouseClient.PostAsync($"/api/v1/erp/purchase-requests/{smallPr.Id}/approve", null);
        Assert.Equal(HttpStatusCode.OK, whApproveSmallResp.StatusCode);
        var approvedSmall = (await whApproveSmallResp.Content.ReadFromJsonAsync<PurchaseRequestOperationalDto>(JsonWebOptions))!;
        Assert.Equal(PurchaseRequestStatuses.Approved, approvedSmall.Status);
    }

    [Fact]
    public void RlsPoliciesScript_EnablesAndForcesRlsOnAllErpTransactionTables()
    {
        var scriptPath = Path.Combine(GetRepoRoot(), "database", "scripts", "02_rls_policies.sql");
        Assert.True(File.Exists(scriptPath), $"Missing RLS policies script at {scriptPath}");

        var sql = File.ReadAllText(scriptPath);
        var transactionTables = new[]
        {
            "sales_orders",
            "sales_order_items",
            "invoices",
            "purchase_requests",
            "purchase_request_items",
            "goods_receipts",
            "goods_receipt_items"
        };

        foreach (var table in transactionTables)
        {
            Assert.Matches(new Regex($@"ALTER\s+TABLE\s+{table}\s+ENABLE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"ALTER\s+TABLE\s+{table}\s+FORCE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"CREATE\s+POLICY\s+\w+\s+ON\s+{table}\b", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"GRANT\s+SELECT\s*,\s*INSERT\s*,\s*UPDATE\s*,\s*DELETE\s+ON\b[^\n;]*\b{table}\b[^\n;]*\bTO\s+app_rw_role\s*;", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"REVOKE\s+ALL\s+ON\b[^\n;]*\b{table}\b[^\n;]*\bFROM\b[^\n;]*ai_connector", RegexOptions.IgnoreCase), sql);
        }
    }

    [Fact]
    public async Task ErpDbContext_GlobalQueryFilter_IsolatesAllTransactionTables()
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

            var whA = new Warehouse { TenantId = tenantA, Code = "MAIN", Name = "Wh A", IsDefault = true };
            var whB = new Warehouse { TenantId = tenantB, Code = "MAIN", Name = "Wh B", IsDefault = true };
            var custA = new Customer { TenantId = tenantA, Code = "CA", Name = "Cust A" };
            var custB = new Customer { TenantId = tenantB, Code = "CB", Name = "Cust B" };
            var prodA = new Product { TenantId = tenantA, Sku = "PA", Name = "Prod A", Unit = "Cái", CostPrice = 10m, SalePrice = 20m };
            var prodB = new Product { TenantId = tenantB, Sku = "PB", Name = "Prod B", Unit = "Cái", CostPrice = 10m, SalePrice = 20m };

            var orderA = new SalesOrder { TenantId = tenantA, OrderNo = "SO-A", CustomerId = custA.Id, WarehouseId = whA.Id, OrderDate = new DateOnly(2026, 12, 2), Subtotal = 20m, TotalAmount = 20m };
            var orderB = new SalesOrder { TenantId = tenantB, OrderNo = "SO-B", CustomerId = custB.Id, WarehouseId = whB.Id, OrderDate = new DateOnly(2026, 12, 2), Subtotal = 20m, TotalAmount = 20m };
            orderA.Items.Add(new SalesOrderItem { TenantId = tenantA, SalesOrderId = orderA.Id, ProductId = prodA.Id, Qty = 1m, UnitPrice = 20m, LineTotal = 20m });
            orderB.Items.Add(new SalesOrderItem { TenantId = tenantB, SalesOrderId = orderB.Id, ProductId = prodB.Id, Qty = 1m, UnitPrice = 20m, LineTotal = 20m });

            var invA = new Invoice { TenantId = tenantA, InvoiceNo = "INV-A", SalesOrderId = orderA.Id, CustomerId = custA.Id, IssueDate = new DateOnly(2026, 12, 2), DueDate = new DateOnly(2026, 12, 17), TotalAmount = 20m };
            var invB = new Invoice { TenantId = tenantB, InvoiceNo = "INV-B", SalesOrderId = orderB.Id, CustomerId = custB.Id, IssueDate = new DateOnly(2026, 12, 2), DueDate = new DateOnly(2026, 12, 17), TotalAmount = 20m };

            var prA = new PurchaseRequest { TenantId = tenantA, RequestNo = "PR-A", WarehouseId = whA.Id, TotalQty = 5m, EstimatedAmount = 50m };
            var prB = new PurchaseRequest { TenantId = tenantB, RequestNo = "PR-B", WarehouseId = whB.Id, TotalQty = 5m, EstimatedAmount = 50m };
            prA.Items.Add(new PurchaseRequestItem { TenantId = tenantA, PurchaseRequestId = prA.Id, ProductId = prodA.Id, QtyRequested = 5m, UnitCost = 10m, LineTotal = 50m });
            prB.Items.Add(new PurchaseRequestItem { TenantId = tenantB, PurchaseRequestId = prB.Id, ProductId = prodB.Id, QtyRequested = 5m, UnitCost = 10m, LineTotal = 50m });

            var grA = new GoodsReceipt { TenantId = tenantA, ReceiptNo = "GR-A", PurchaseRequestId = prA.Id, WarehouseId = whA.Id };
            var grB = new GoodsReceipt { TenantId = tenantB, ReceiptNo = "GR-B", PurchaseRequestId = prB.Id, WarehouseId = whB.Id };
            grA.Items.Add(new GoodsReceiptItem { TenantId = tenantA, GoodsReceiptId = grA.Id, ProductId = prodA.Id, QtyReceived = 5m, UnitCost = 10m });
            grB.Items.Add(new GoodsReceiptItem { TenantId = tenantB, GoodsReceiptId = grB.Id, ProductId = prodB.Id, QtyReceived = 5m, UnitCost = 10m });

            db.Warehouses.AddRange(whA, whB);
            db.Customers.AddRange(custA, custB);
            db.Products.AddRange(prodA, prodB);
            db.SalesOrders.AddRange(orderA, orderB);
            db.Invoices.AddRange(invA, invB);
            db.PurchaseRequests.AddRange(prA, prB);
            db.GoodsReceipts.AddRange(grA, grB);
            await db.SaveChangesAsync();
        }

        await using (var db = new ErpDbContext(options, tenantContext))
        {
            tenantContext.Clear();
            Assert.Empty(await db.SalesOrders.ToListAsync());
            Assert.Empty(await db.SalesOrderItems.ToListAsync());
            Assert.Empty(await db.Invoices.ToListAsync());
            Assert.Empty(await db.PurchaseRequests.ToListAsync());
            Assert.Empty(await db.PurchaseRequestItems.ToListAsync());
            Assert.Empty(await db.GoodsReceipts.ToListAsync());
            Assert.Empty(await db.GoodsReceiptItems.ToListAsync());

            tenantContext.SetContext(tenantA, Guid.NewGuid(), WorkspaceRoles.Owner);
            Assert.Single(await db.SalesOrders.ToListAsync());
            Assert.Single(await db.SalesOrderItems.ToListAsync());
            Assert.Single(await db.Invoices.ToListAsync());
            Assert.Single(await db.PurchaseRequests.ToListAsync());
            Assert.Single(await db.PurchaseRequestItems.ToListAsync());
            Assert.Single(await db.GoodsReceipts.ToListAsync());
            Assert.Single(await db.GoodsReceiptItems.ToListAsync());
        }
    }

    [Fact]
    public async Task TransactionEndpoints_EnforceTenantIsolation_AndRejectNullItemsWithout500()
    {
        await using var app = new TransactionTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Iso Alpha", "iso-alpha");
        var tenantB = await app.BootstrapTenantWithAllRolesAsync("Iso Beta", "iso-beta");

        using var ownerAClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var whAClient = app.CreateAuthorizedClient(tenantA.WarehouseToken);
        using var ownerBClient = app.CreateAuthorizedClient(tenantB.OwnerToken);

        var (whA, prodA, custA) = await SeedCatalogAsync(ownerAClient, whAClient, "ISO-1", 10_000m, 20_000m, 10m);

        var orderA = (await (await ownerAClient.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            orderNo = "SO-ISO-A",
            customerId = custA.Id,
            warehouseId = whA.Id,
            items = new[] { new { productId = prodA.Id, qty = 2m } }
        })).Content.ReadFromJsonAsync<OrderFinancialDto>())!;
        Assert.Equal(HttpStatusCode.OK, (await ownerAClient.PostAsync($"/api/v1/erp/orders/{orderA.Id}/confirm", null)).StatusCode);
        var orderAConfirmed = (await ownerAClient.GetFromJsonAsync<OrderFinancialDto>($"/api/v1/erp/orders/{orderA.Id}"))!;

        var prA = (await (await ownerAClient.PostAsJsonAsync("/api/v1/erp/purchase-requests", new
        {
            requestNo = "PR-ISO-A",
            warehouseId = whA.Id,
            autoApprove = true,
            items = new[] { new { productId = prodA.Id, qtyRequested = 5m } }
        })).Content.ReadFromJsonAsync<PurchaseRequestFinancialDto>())!;

        var grA = (await (await whAClient.PostAsJsonAsync("/api/v1/erp/goods-receipts", new
        {
            receiptNo = "GR-ISO-A",
            purchaseRequestId = prA.Id,
            items = new[] { new { productId = prodA.Id, qtyReceived = 5m } }
        })).Content.ReadFromJsonAsync<GoodsReceiptOperationalDto>())!;

        // Tenant B sees empty lists and gets 404 NotFound on all Tenant A IDs
        Assert.Empty((await ownerBClient.GetFromJsonAsync<List<OrderFinancialDto>>("/api/v1/erp/orders"))!);
        Assert.Empty((await ownerBClient.GetFromJsonAsync<List<InvoiceDto>>("/api/v1/erp/invoices"))!);
        Assert.Empty((await ownerBClient.GetFromJsonAsync<List<PurchaseRequestFinancialDto>>("/api/v1/erp/purchase-requests"))!);
        Assert.Empty((await ownerBClient.GetFromJsonAsync<List<GoodsReceiptDto>>("/api/v1/erp/goods-receipts"))!);

        Assert.Equal(HttpStatusCode.NotFound, (await ownerBClient.GetAsync($"/api/v1/erp/orders/{orderA.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ownerBClient.PostAsync($"/api/v1/erp/orders/{orderA.Id}/confirm", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ownerBClient.PostAsync($"/api/v1/erp/orders/{orderA.Id}/complete", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ownerBClient.PostAsync($"/api/v1/erp/orders/{orderA.Id}/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ownerBClient.GetAsync($"/api/v1/erp/invoices/{orderAConfirmed.InvoiceId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ownerBClient.PostAsJsonAsync($"/api/v1/erp/invoices/{orderAConfirmed.InvoiceId}/payments", new { amount = 1000m })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ownerBClient.GetAsync($"/api/v1/erp/purchase-requests/{prA.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ownerBClient.GetAsync($"/api/v1/erp/goods-receipts/{grA.Id}")).StatusCode);

        // Null array items in JSON return 400 BadRequest (never 500)
        using var nullOrderItemJson = new StringContent($$"""{"customerId":"{{custA.Id}}","items":[null]}""", System.Text.Encoding.UTF8, "application/json");
        var nullOrderResp = await ownerAClient.PostAsync("/api/v1/erp/orders", nullOrderItemJson);
        Assert.Equal(HttpStatusCode.BadRequest, nullOrderResp.StatusCode);

        using var nullPrItemJson = new StringContent($$"""{"warehouseId":"{{whA.Id}}","items":[null]}""", System.Text.Encoding.UTF8, "application/json");
        var nullPrResp = await ownerAClient.PostAsync("/api/v1/erp/purchase-requests", nullPrItemJson);
        Assert.Equal(HttpStatusCode.BadRequest, nullPrResp.StatusCode);

        using var nullGrItemJson = new StringContent($$"""{"purchaseRequestId":"{{prA.Id}}","items":[null]}""", System.Text.Encoding.UTF8, "application/json");
        var nullGrResp = await whAClient.PostAsync("/api/v1/erp/goods-receipts", nullGrItemJson);
        Assert.Equal(HttpStatusCode.BadRequest, nullGrResp.StatusCode);
    }

    [Fact]
    public async Task CreateDraftOrder_WhenDiscountOrTaxIsNegative_ReturnsBadRequest()
    {
        await using var app = new TransactionTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Neg Disc Tax", "neg-disc-tax");

        using var ownerClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var whClient = app.CreateAuthorizedClient(tenantA.WarehouseToken);

        var (wh, prod, cust) = await SeedCatalogAsync(ownerClient, whClient, "NEG-DT-1", 10_000m, 20_000m, 10m);

        var negDiscountResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            orderNo = "SO-NEG-DISC",
            customerId = cust.Id,
            warehouseId = wh.Id,
            discountAmount = -100m,
            taxAmount = 0m,
            items = new[] { new { productId = prod.Id, qty = 1m } }
        });
        Assert.Equal(HttpStatusCode.BadRequest, negDiscountResp.StatusCode);
        Assert.Contains("INVALID_DISCOUNT", await negDiscountResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var negTaxResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            orderNo = "SO-NEG-TAX",
            customerId = cust.Id,
            warehouseId = wh.Id,
            discountAmount = 0m,
            taxAmount = -50m,
            items = new[] { new { productId = prod.Id, qty = 1m } }
        });
        Assert.Equal(HttpStatusCode.BadRequest, negTaxResp.StatusCode);
        Assert.Contains("INVALID_TAX", await negTaxResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "PostgresDocker")]
    public async Task ForceRls_OnTransactionTables_IsolatesTenantsAndPreventsConcurrentOversell()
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

        await using var pgApp = new PostgresTransactionTestFactory(appRwConnString);
        var tenantA = await pgApp.BootstrapTenantWithAllRolesAsync("PG Tx A", "pg-tx-a");
        var tenantB = await pgApp.BootstrapTenantWithAllRolesAsync("PG Tx B", "pg-tx-b");

        using var ownerAClient = pgApp.CreateAuthorizedClient(tenantA.OwnerToken);
        using var whAClient = pgApp.CreateAuthorizedClient(tenantA.WarehouseToken);
        using var ownerBClient = pgApp.CreateAuthorizedClient(tenantB.OwnerToken);

        var (whA, prodA, custA) = await SeedCatalogAsync(ownerAClient, whAClient, "PG-TX-1", 50_000m, 80_000m, 5m);
        var order1 = (await (await ownerAClient.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            orderNo = "PG-SO-1",
            customerId = custA.Id,
            warehouseId = whA.Id,
            items = new[] { new { productId = prodA.Id, qty = 5m } }
        })).Content.ReadFromJsonAsync<OrderFinancialDto>())!;
        var order2 = (await (await ownerAClient.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            orderNo = "PG-SO-2",
            customerId = custA.Id,
            warehouseId = whA.Id,
            items = new[] { new { productId = prodA.Id, qty = 5m } }
        })).Content.ReadFromJsonAsync<OrderFinancialDto>())!;

        var results = await Task.WhenAll(
            Task.Run(async () =>
            {
                using var c = pgApp.CreateAuthorizedClient(tenantA.OwnerToken);
                return await c.PostAsync($"/api/v1/erp/orders/{order1.Id}/confirm", null);
            }),
            Task.Run(async () =>
            {
                using var c = pgApp.CreateAuthorizedClient(tenantA.OwnerToken);
                return await c.PostAsync($"/api/v1/erp/orders/{order2.Id}/confirm", null);
            }));

        Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.Conflict);

        Assert.Empty((await ownerBClient.GetFromJsonAsync<List<OrderFinancialDto>>("/api/v1/erp/orders"))!);
        Assert.Empty((await ownerBClient.GetFromJsonAsync<List<InvoiceDto>>("/api/v1/erp/invoices"))!);
    }

    private static async Task<(WarehouseDto Warehouse, ProductFinancialDto Product, CustomerDto Customer)> SeedCatalogAsync(
        HttpClient ownerClient,
        HttpClient warehouseClient,
        string sku,
        decimal costPrice,
        decimal salePrice,
        decimal initialQty)
    {
        var warehouses = (await ownerClient.GetFromJsonAsync<List<WarehouseDto>>("/api/v1/erp/warehouses"))!;
        var mainWh = Assert.Single(warehouses);

        var prodResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/products", new
        {
            sku,
            name = $"Sản phẩm {sku}",
            category = "Hàng hóa",
            unit = "Cái",
            costPrice,
            salePrice,
            reorderPoint = 5m,
            leadTimeDays = 3
        });
        prodResp.EnsureSuccessStatusCode();
        var product = (await prodResp.Content.ReadFromJsonAsync<ProductFinancialDto>())!;

        if (initialQty != 0m)
        {
            var adjResp = await warehouseClient.PostAsJsonAsync("/api/v1/erp/inventory/adjustments", new
            {
                warehouseId = mainWh.Id,
                productId = product.Id,
                qtyDelta = initialQty
            });
            adjResp.EnsureSuccessStatusCode();
        }

        var custResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/customers", new
        {
            code = $"KH-{sku}",
            name = $"Khách hàng {sku}",
            email = $"kh-{sku.ToLowerInvariant()}@sme.vn",
            phone = "0909123456",
            shippingAddress = "123 Lê Lợi, Q1, TP.HCM"
        });
        custResp.EnsureSuccessStatusCode();
        var customer = (await custResp.Content.ReadFromJsonAsync<CustomerDto>())!;

        return (mainWh, product, customer);
    }

    private static void AssertNoMonetaryFields(string json)
    {
        foreach (var forbidden in new[]
        {
            "unitPrice", "unit_price",
            "unitCost", "unit_cost",
            "lineTotal", "line_total",
            "subtotal",
            "discountAmount", "discount_amount",
            "taxAmount", "tax_amount",
            "totalAmount", "total_amount",
            "totalCost", "total_cost"
        })
        {
            Assert.DoesNotContain($"\"{forbidden}\"", json, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void AssertNoCostFields(string json)
    {
        foreach (var forbidden in new[] { "unitCost", "unit_cost", "totalCost", "total_cost" })
        {
            Assert.DoesNotContain($"\"{forbidden}\"", json, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void AssertNoCostOrEstimatedFields(string json)
    {
        foreach (var forbidden in new[]
        {
            "estimatedAmount", "estimated_amount",
            "unitCost", "unit_cost",
            "lineTotal", "line_total"
        })
        {
            Assert.DoesNotContain($"\"{forbidden}\"", json, StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed record TenantRoleBundle(
        Guid TenantId,
        Guid OwnerUserId,
        string OwnerToken,
        string AccountantToken,
        string WarehouseToken,
        string Sales1Token,
        string Sales2Token);

    private abstract class TransactionWebFactoryBase : WebApplicationFactory<Program>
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
            var provisionResp = await adminClient.PostAsJsonAsync("/api/v1/admin/tenants", new
            {
                name,
                slug,
                plan = "Pro",
                timezone = "Asia/Ho_Chi_Minh",
                currencyCode = "VND",
                replyToEmail = $"reply@{slug}.vn",
                monthlyTokenQuota = 1_000_000L,
                ownerEmail = $"owner@{slug}.vn",
                warehousePrMaxQtyLimit = 50
            });
            provisionResp.EnsureSuccessStatusCode();
            var provisioned = (await provisionResp.Content.ReadFromJsonAsync<ProvisionTenantResponse>())!;

            using var anonClient = CreateClient();
            var ownerAuth = await AcceptInvitationAsync(anonClient, provisioned.OwnerInvitation.InviteToken, "Owner User");
            using var ownerClient = CreateAuthorizedClient(ownerAuth.AccessToken);

            var accToken = await InviteAndAcceptAsync(ownerClient, anonClient, $"acc@{slug}.vn", WorkspaceRoles.Accountant, "Accountant User");
            var whToken = await InviteAndAcceptAsync(ownerClient, anonClient, $"wh@{slug}.vn", WorkspaceRoles.WarehouseManager, "Warehouse User");
            var sales1Token = await InviteAndAcceptAsync(ownerClient, anonClient, $"sales1@{slug}.vn", WorkspaceRoles.SalesStaff, "Sales One");
            var sales2Token = await InviteAndAcceptAsync(ownerClient, anonClient, $"sales2@{slug}.vn", WorkspaceRoles.SalesStaff, "Sales Two");

            return new TenantRoleBundle(
                provisioned.Tenant.Id,
                ownerAuth.User.Id,
                ownerAuth.AccessToken,
                accToken,
                whToken,
                sales1Token,
                sales2Token);
        }

        private async Task<string> EnsureAdminTokenAsync()
        {
            const string adminEmail = "tx-platform-admin@sme.local";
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

    private sealed class TransactionTestFactory : TransactionWebFactoryBase
    {
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"sme_tx_test_{Guid.NewGuid():N}.db");
        private readonly string _connectionString;

        public TransactionTestFactory()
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

    private sealed class PostgresTransactionTestFactory : TransactionWebFactoryBase
    {
        private readonly string _connectionString;

        public PostgresTransactionTestFactory(string connectionString)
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

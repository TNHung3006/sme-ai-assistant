using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.ErpCore.Contracts;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Jobs;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.Modules.IdentityTenancy.Domain;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.IntegrationTests.ErpCore;

public sealed class ExcelImportTests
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
    public async Task ImportOrders_DryRunPreview_ReportsInvalidRowsWithoutWritingDb()
    {
        await using var app = new ImportTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Preview Alpha", "preview-alpha");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        using var whClient = app.CreateAuthorizedClient(tenant.WarehouseToken);
        using var accClient = app.CreateAuthorizedClient(tenant.AccountantToken);

        var (_, product, customer) = await SeedCatalogAsync(ownerClient, whClient, "SKU-PREV-1", 40_000m, 85_000m, 15m);

        // 1. Upload real .xlsx with 1 valid row and 2 invalid rows (unknown customer + negative qty)
        using var xlsxStream = BuildXlsxStream(
            ["order_no", "external_ref_id", "customer_code", "sku", "qty", "unit_price", "order_date"],
            [
                ["EXT-XLSX-01", "POS-XLSX-01", customer.Code, product.Sku, 2, 85_000, "2026-12-01"],
                ["EXT-XLSX-02", "POS-XLSX-02", "UNKNOWN-KH", product.Sku, 1, 85_000, "2026-12-01"],
                ["EXT-XLSX-03", "POS-XLSX-03", customer.Code, product.Sku, -3, 85_000, "2026-12-01"]
            ]);

        var xlsxResp = await PostImportPreviewAsync(accClient, ImportEntityTypes.Orders, "orders.xlsx", xlsxStream);
        Assert.Equal(HttpStatusCode.OK, xlsxResp.StatusCode);
        var xlsxPreview = (await xlsxResp.Content.ReadFromJsonAsync<ImportPreviewDto>(JsonWebOptions))!;

        Assert.Equal(ImportJobStatuses.Previewed, xlsxPreview.Status);
        Assert.Equal(ImportEntityTypes.Orders, xlsxPreview.EntityType);
        Assert.Equal(3, xlsxPreview.TotalRows);
        Assert.Equal(1, xlsxPreview.ValidRows);
        Assert.Equal(2, xlsxPreview.InvalidRows);
        Assert.Contains("order_no", xlsxPreview.DetectedHeaders);
        Assert.Equal("order_no", xlsxPreview.SuggestedMapping["order_no"]);
        Assert.Equal("customer_code", xlsxPreview.SuggestedMapping["customer_code"]);
        Assert.Equal("sku", xlsxPreview.SuggestedMapping["sku"]);
        Assert.NotEmpty(xlsxPreview.SampleRows);
        Assert.Contains(xlsxPreview.Errors, e => e.RowNumber == 3 && e.Code == "CUSTOMER_NOT_FOUND");
        Assert.Contains(xlsxPreview.Errors, e => e.RowNumber == 4 && e.Code == "INVALID_QUANTITY");

        // 2. Upload real .csv with 1 valid row and 1 invalid row (unknown SKU)
        var csv = string.Join("\n",
            "order_no,external_ref_id,customer_code,sku,qty,unit_price",
            $"EXT-CSV-01,POS-CSV-01,{customer.Code},{product.Sku},3,80000",
            $"EXT-CSV-02,POS-CSV-02,{customer.Code},MISSING-SKU,2,80000");

        using var csvStream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var csvResp = await PostImportPreviewAsync(accClient, ImportEntityTypes.Orders, "orders.csv", csvStream);
        Assert.Equal(HttpStatusCode.OK, csvResp.StatusCode);
        var csvPreview = (await csvResp.Content.ReadFromJsonAsync<ImportPreviewDto>(JsonWebOptions))!;

        Assert.Equal(ImportJobStatuses.Previewed, csvPreview.Status);
        Assert.Equal(2, csvPreview.TotalRows);
        Assert.Equal(1, csvPreview.ValidRows);
        Assert.Equal(1, csvPreview.InvalidRows);
        Assert.Contains(csvPreview.Errors, e => e.RowNumber == 3 && e.Code == "PRODUCT_NOT_FOUND");

        // Verify GET /api/v1/erp/imports/{jobId} reflects Previewed state
        var jobDto = (await accClient.GetFromJsonAsync<ImportJobDto>($"/api/v1/erp/imports/{xlsxPreview.JobId}", JsonWebOptions))!;
        Assert.Equal(ImportJobStatuses.Previewed, jobDto.Status);
        Assert.Equal(3, jobDto.TotalRows);
        Assert.Equal(2, jobDto.FailedRows);

        // Verify 0 orders and 0 invoices written during dry-run preview
        Assert.Empty((await ownerClient.GetFromJsonAsync<List<OrderFinancialDto>>("/api/v1/erp/orders", JsonWebOptions))!);
        Assert.Empty((await ownerClient.GetFromJsonAsync<List<InvoiceDto>>("/api/v1/erp/invoices", JsonWebOptions))!);
    }

    [Fact]
    public async Task ImportOrders_ConfirmBatch_UpsertsByExternalRefAndSkipsStockDeduction()
    {
        await using var app = new ImportTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Sync Alpha", "sync-alpha");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        using var whClient = app.CreateAuthorizedClient(tenant.WarehouseToken);
        using var accClient = app.CreateAuthorizedClient(tenant.AccountantToken);

        var (_, prod1, customer) = await SeedCatalogAsync(ownerClient, whClient, "SKU-SYNC-1", 50_000m, 100_000m, 20m);
        var prod2Resp = await ownerClient.PostAsJsonAsync("/api/v1/erp/products", new
        {
            sku = "SKU-SYNC-2",
            name = "Sản phẩm Sync 2",
            category = "Hàng hóa",
            unit = "Cái",
            costPrice = 30_000m,
            salePrice = 60_000m
        });
        prod2Resp.EnsureSuccessStatusCode();
        var prod2 = (await prod2Resp.Content.ReadFromJsonAsync<ProductFinancialDto>(JsonWebOptions))!;

        // Step 1: Preview Excel with mapped custom Vietnamese/alias headers for 2 orders (1 multi-line order + 1 single-line order)
        using var initialXlsx = BuildXlsxStream(
            ["MaDon", "MaThamChieu", "MaKH", "MaSKU", "SoLuong", "DonGia", "NgayDat", "TrangThai"],
            [
                ["EXT-ORD-100", "POS-REF-100", customer.Code, prod1.Sku, 4, 95_000, "2026-12-01", "Confirmed"],
                ["EXT-ORD-100", "POS-REF-100", customer.Code, prod2.Sku, 2, 55_000, "2026-12-01", "Confirmed"],
                ["EXT-ORD-101", "POS-REF-101", customer.Code, prod1.Sku, 1, 100_000, "2026-12-01", "Completed"]
            ]);

        var previewResp = await PostImportPreviewAsync(accClient, ImportEntityTypes.Orders, "pos_orders.xlsx", initialXlsx);
        Assert.Equal(HttpStatusCode.OK, previewResp.StatusCode);
        var preview = (await previewResp.Content.ReadFromJsonAsync<ImportPreviewDto>(JsonWebOptions))!;

        var mappingOverride = new Dictionary<string, string>
        {
            ["order_no"] = "MaDon",
            ["external_ref_id"] = "MaThamChieu",
            ["customer_code"] = "MaKH",
            ["sku"] = "MaSKU",
            ["qty"] = "SoLuong",
            ["unit_price"] = "DonGia",
            ["order_date"] = "NgayDat",
            ["status"] = "TrangThai"
        };

        // Step 2: Confirm -> transitions to Processing & enqueues Hangfire job
        var confirmResp = await accClient.PostAsJsonAsync($"/api/v1/erp/imports/{preview.JobId}/confirm", new
        {
            columnMapping = mappingOverride
        });
        Assert.Equal(HttpStatusCode.OK, confirmResp.StatusCode);
        var processingJob = (await confirmResp.Content.ReadFromJsonAsync<ImportJobDto>(JsonWebOptions))!;
        Assert.Equal(ImportJobStatuses.Processing, processingJob.Status);

        // Execute Hangfire job deterministically
        using (var scope = app.Services.CreateScope())
        {
            var jobRunner = scope.ServiceProvider.GetRequiredService<ExecuteImportJob>();
            await jobRunner.ExecuteBatchAsync(tenant.TenantId, preview.JobId);
        }

        var completedJob = (await accClient.GetFromJsonAsync<ImportJobDto>($"/api/v1/erp/imports/{preview.JobId}", JsonWebOptions))!;
        Assert.Equal(ImportJobStatuses.Completed, completedJob.Status);
        Assert.Equal(3, completedJob.TotalRows);
        Assert.Equal(3, completedJob.InsertedRows);
        Assert.Equal(0, completedJob.UpdatedRows);
        Assert.Equal(0, completedJob.FailedRows);

        // Verify orders written with Origin = ExternalSync, correct totals, ZERO stock deduction, ZERO auto-invoices
        var orders = (await ownerClient.GetFromJsonAsync<List<OrderFinancialDto>>("/api/v1/erp/orders", JsonWebOptions))!;
        Assert.Equal(2, orders.Count);
        var ord100 = Assert.Single(orders, o => o.ExternalRefId == "POS-REF-100");
        Assert.Equal(OrderOrigins.ExternalSync, ord100.Origin);
        Assert.Equal("EXT-ORD-100", ord100.OrderNo);
        Assert.Equal(2, ord100.Items.Count);
        Assert.Equal(490_000m, ord100.TotalAmount);
        Assert.Null(ord100.InvoiceId);

        var balances = (await ownerClient.GetFromJsonAsync<List<InventoryBalanceDto>>("/api/v1/erp/inventory", JsonWebOptions))!;
        Assert.Equal(20m, Assert.Single(balances).QtyOnHand);

        var txns = (await ownerClient.GetFromJsonAsync<List<InventoryTransactionFinancialDto>>("/api/v1/erp/inventory/transactions", JsonWebOptions))!;
        Assert.DoesNotContain(txns, t => t.RefType == InventoryRefTypes.SalesOrder);

        var invoices = (await ownerClient.GetFromJsonAsync<List<InvoiceDto>>("/api/v1/erp/invoices", JsonWebOptions))!;
        Assert.Empty(invoices);

        // Re-import SAME external_ref_id ("POS-REF-100") with updated qty/status -> MUST update instead of duplicating!
        var replayCsv = string.Join("\n",
            "order_no,external_ref_id,customer_code,sku,qty,unit_price,order_date,status",
            $"EXT-ORD-100,POS-REF-100,{customer.Code},{prod1.Sku},6,95000,2026-12-01,Completed");

        using var replayStream = new MemoryStream(Encoding.UTF8.GetBytes(replayCsv));
        var replayPreview = (await (await PostImportPreviewAsync(accClient, ImportEntityTypes.Orders, "replay.csv", replayStream))
            .Content.ReadFromJsonAsync<ImportPreviewDto>(JsonWebOptions))!;

        var replayConfirmResp = await accClient.PostAsJsonAsync($"/api/v1/erp/imports/{replayPreview.JobId}/confirm", new { });
        Assert.Equal(HttpStatusCode.OK, replayConfirmResp.StatusCode);

        using (var scope = app.Services.CreateScope())
        {
            var jobRunner = scope.ServiceProvider.GetRequiredService<ExecuteImportJob>();
            await jobRunner.ExecuteBatchAsync(tenant.TenantId, replayPreview.JobId);
        }

        var replayJob = (await accClient.GetFromJsonAsync<ImportJobDto>($"/api/v1/erp/imports/{replayPreview.JobId}", JsonWebOptions))!;
        Assert.Equal(ImportJobStatuses.Completed, replayJob.Status);
        Assert.Equal(0, replayJob.InsertedRows);
        Assert.Equal(1, replayJob.UpdatedRows);
        Assert.Equal(0, replayJob.FailedRows);

        var ordersAfterReplay = (await ownerClient.GetFromJsonAsync<List<OrderFinancialDto>>("/api/v1/erp/orders", JsonWebOptions))!;
        Assert.Equal(2, ordersAfterReplay.Count);
        var updatedOrd100 = Assert.Single(ordersAfterReplay, o => o.ExternalRefId == "POS-REF-100");
        Assert.Equal(SalesOrderStatuses.Completed, updatedOrd100.Status);
        Assert.Single(updatedOrd100.Items);
        Assert.Equal(570_000m, updatedOrd100.TotalAmount);

        // Inventory STILL untouched at 20m!
        var balancesAfterReplay = (await ownerClient.GetFromJsonAsync<List<InventoryBalanceDto>>("/api/v1/erp/inventory", JsonWebOptions))!;
        Assert.Equal(20m, Assert.Single(balancesAfterReplay).QtyOnHand);
    }

    [Fact]
    public async Task ImportProducts_AsWarehouseManager_RejectsCostPriceColumnAndBlocksSalesStaff()
    {
        await using var app = new ImportTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Rbac Import Co", "rbac-import-co");
        var tenantB = await app.BootstrapTenantWithAllRolesAsync("Rbac Import Beta", "rbac-import-beta");

        using var ownerClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var whClient = app.CreateAuthorizedClient(tenantA.WarehouseToken);
        using var accClient = app.CreateAuthorizedClient(tenantA.AccountantToken);
        using var salesClient = app.CreateAuthorizedClient(tenantA.Sales1Token);
        using var tenantBClient = app.CreateAuthorizedClient(tenantB.OwnerToken);

        // 1. SalesStaff is completely blocked (403 Forbidden) on all import endpoints
        using var salesCsv = new MemoryStream(Encoding.UTF8.GetBytes("sku,name,unit,sale_price\nS1,Prod 1,Cai,10000"));
        Assert.Equal(HttpStatusCode.Forbidden, (await PostImportPreviewAsync(salesClient, ImportEntityTypes.Products, "p.csv", salesCsv)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await salesClient.GetAsync("/api/v1/erp/imports")).StatusCode);

        // 2. Accountant blocked from Products & Inventory; WarehouseManager blocked from Orders & Invoices
        using var accProdCsv = new MemoryStream(Encoding.UTF8.GetBytes("sku,name,unit,sale_price\nS1,Prod 1,Cai,10000"));
        Assert.Equal(HttpStatusCode.Forbidden, (await PostImportPreviewAsync(accClient, ImportEntityTypes.Products, "p.csv", accProdCsv)).StatusCode);

        using var whOrderCsv = new MemoryStream(Encoding.UTF8.GetBytes("order_no,customer_code,sku,qty\nSO1,C1,S1,1"));
        Assert.Equal(HttpStatusCode.Forbidden, (await PostImportPreviewAsync(whClient, ImportEntityTypes.Orders, "o.csv", whOrderCsv)).StatusCode);

        // 3. WarehouseManager uploading Products WITH cost_price column -> 403 COST_PRICE_FORBIDDEN
        using var costPriceCsv = new MemoryStream(Encoding.UTF8.GetBytes("sku,name,unit,cost_price,sale_price\nWH-COST-1,Sp Co Gia Von,Cai,50000,90000"));
        var costPriceResp = await PostImportPreviewAsync(whClient, ImportEntityTypes.Products, "with_cost.csv", costPriceCsv);
        Assert.Equal(HttpStatusCode.Forbidden, costPriceResp.StatusCode);
        Assert.Contains("COST_PRICE_FORBIDDEN", await costPriceResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // 4. Owner seeds existing product with CostPrice = 75_000, then WarehouseManager imports Products WITHOUT cost_price -> succeeds & preserves CostPrice
        var seedResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/products", new
        {
            sku = "WH-SAFE-1",
            name = "Sp Goc",
            unit = "Cái",
            costPrice = 75_000m,
            salePrice = 110_000m
        });
        seedResp.EnsureSuccessStatusCode();

        var safeCsv = string.Join("\n",
            "sku,name,category,unit,sale_price,reorder_point,lead_time_days,external_ref_id",
            "WH-SAFE-1,Sp Cap Nhat,Phu Kien,Cái,120000,10,5,EXT-P-1",
            "WH-SAFE-2,Sp Moi,Phu Kien,Hộp,45000,3,2,EXT-P-2");
        using var safeStream = new MemoryStream(Encoding.UTF8.GetBytes(safeCsv));
        var safePreviewResp = await PostImportPreviewAsync(whClient, ImportEntityTypes.Products, "safe_products.csv", safeStream);
        Assert.Equal(HttpStatusCode.OK, safePreviewResp.StatusCode);
        var safePreview = (await safePreviewResp.Content.ReadFromJsonAsync<ImportPreviewDto>(JsonWebOptions))!;

        var confirmSafe = await whClient.PostAsJsonAsync($"/api/v1/erp/imports/{safePreview.JobId}/confirm", new { });
        Assert.Equal(HttpStatusCode.OK, confirmSafe.StatusCode);

        using (var scope = app.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ExecuteImportJob>()
                .ExecuteBatchAsync(tenantA.TenantId, safePreview.JobId);
        }

        var jobResult = (await whClient.GetFromJsonAsync<ImportJobDto>($"/api/v1/erp/imports/{safePreview.JobId}", JsonWebOptions))!;
        Assert.Equal(ImportJobStatuses.Completed, jobResult.Status);
        Assert.Equal(1, jobResult.InsertedRows);
        Assert.Equal(1, jobResult.UpdatedRows);

        var products = (await ownerClient.GetFromJsonAsync<List<ProductFinancialDto>>("/api/v1/erp/products", JsonWebOptions))!;
        var updatedProd = Assert.Single(products, p => p.Sku == "WH-SAFE-1");
        Assert.Equal(75_000m, updatedProd.CostPrice);
        Assert.Equal(120_000m, updatedProd.SalePrice);
        var insertedProd = Assert.Single(products, p => p.Sku == "WH-SAFE-2");
        Assert.Equal(0m, insertedProd.CostPrice);

        // 5. Inventory import as WarehouseManager -> sets balance & writes ExternalSync ADJUST transaction
        var invCsv = "warehouse_code,sku,qty_on_hand\nMAIN,WH-SAFE-2,42";
        using var invStream = new MemoryStream(Encoding.UTF8.GetBytes(invCsv));
        var invPreview = (await (await PostImportPreviewAsync(whClient, ImportEntityTypes.Inventory, "inv.csv", invStream))
            .Content.ReadFromJsonAsync<ImportPreviewDto>(JsonWebOptions))!;
        Assert.Equal(HttpStatusCode.OK, (await whClient.PostAsJsonAsync($"/api/v1/erp/imports/{invPreview.JobId}/confirm", new { })).StatusCode);

        using (var scope = app.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ExecuteImportJob>()
                .ExecuteBatchAsync(tenantA.TenantId, invPreview.JobId);
        }

        var invBalances = (await whClient.GetFromJsonAsync<List<InventoryBalanceDto>>("/api/v1/erp/inventory", JsonWebOptions))!;
        var syncedBal = Assert.Single(invBalances, b => b.ProductSku == "WH-SAFE-2");
        Assert.Equal(42m, syncedBal.QtyOnHand);

        var invTxns = (await ownerClient.GetFromJsonAsync<List<InventoryTransactionFinancialDto>>("/api/v1/erp/inventory/transactions", JsonWebOptions))!;
        Assert.Contains(invTxns, t => t.ProductSku == "WH-SAFE-2"
            && t.TxnType == InventoryTxnTypes.Adjust
            && t.RefType == InventoryRefTypes.ExternalSync
            && t.QtyDelta == 42m);

        // 6. Tenant isolation: Tenant B sees 0 jobs & gets 404 for Tenant A's import job
        Assert.Empty((await tenantBClient.GetFromJsonAsync<List<ImportJobDto>>("/api/v1/erp/imports", JsonWebOptions))!);
        Assert.Equal(HttpStatusCode.NotFound, (await tenantBClient.GetAsync($"/api/v1/erp/imports/{safePreview.JobId}")).StatusCode);
    }

    [Fact]
    public async Task ImportInventory_DuplicateWarehouseSkuRows_ReportsErrorInPreviewAndCompletesBatchWithoutCrashing()
    {
        await using var app = new ImportTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Dup Inv Co", "dup-inv-co");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        using var whClient = app.CreateAuthorizedClient(tenant.WarehouseToken);

        var (mainWh, product, _) = await SeedCatalogAsync(ownerClient, whClient, "SKU-DUP-INV", 20_000m, 40_000m, 0m);

        var dupInvCsv = string.Join("\n",
            "warehouse_code,sku,qty_on_hand",
            $"{mainWh.Code},{product.Sku},15",
            $"{mainWh.Code},{product.Sku},99",
            $",{product.Sku},77");

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(dupInvCsv));
        var previewResp = await PostImportPreviewAsync(whClient, ImportEntityTypes.Inventory, "dup_inv.csv", stream);
        Assert.Equal(HttpStatusCode.OK, previewResp.StatusCode);

        var preview = (await previewResp.Content.ReadFromJsonAsync<ImportPreviewDto>(JsonWebOptions))!;
        Assert.Equal(ImportJobStatuses.Previewed, preview.Status);
        Assert.Equal(3, preview.TotalRows);
        Assert.Equal(1, preview.ValidRows);
        Assert.Equal(2, preview.InvalidRows);
        Assert.Contains(preview.Errors, e => e.RowNumber == 3 && e.Code == "DUPLICATE_INVENTORY_KEY");
        Assert.Contains(preview.Errors, e => e.RowNumber == 4 && e.Code == "DUPLICATE_INVENTORY_KEY");

        var confirmResp = await whClient.PostAsJsonAsync($"/api/v1/erp/imports/{preview.JobId}/confirm", new { });
        Assert.Equal(HttpStatusCode.OK, confirmResp.StatusCode);

        using (var scope = app.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ExecuteImportJob>()
                .ExecuteBatchAsync(tenant.TenantId, preview.JobId);
        }

        var job = (await whClient.GetFromJsonAsync<ImportJobDto>($"/api/v1/erp/imports/{preview.JobId}", JsonWebOptions))!;
        Assert.Equal(ImportJobStatuses.Completed, job.Status);
        Assert.Equal(1, job.InsertedRows);
        Assert.Equal(0, job.UpdatedRows);
        Assert.Equal(2, job.FailedRows);
        Assert.Contains(job.Errors, e => e.RowNumber == 3 && e.Code == "DUPLICATE_INVENTORY_KEY");
        Assert.Contains(job.Errors, e => e.RowNumber == 4 && e.Code == "DUPLICATE_INVENTORY_KEY");

        var balances = (await whClient.GetFromJsonAsync<List<InventoryBalanceDto>>("/api/v1/erp/inventory", JsonWebOptions))!;
        var balance = Assert.Single(balances, b => b.ProductSku == product.Sku);
        Assert.Equal(15m, balance.QtyOnHand);
    }

    [Fact]
    public async Task ImportInvoices_ConfirmBatch_UpsertsIdempotently_AndGlobalQueryFilterIsolatesImportJobs()
    {
        await using var app = new ImportTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Invoice Imp Alpha", "inv-imp-alpha");
        var tenantB = await app.BootstrapTenantWithAllRolesAsync("Invoice Imp Beta", "inv-imp-beta");

        using var ownerAClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var whAClient = app.CreateAuthorizedClient(tenantA.WarehouseToken);
        using var accAClient = app.CreateAuthorizedClient(tenantA.AccountantToken);

        var (_, _, customerA) = await SeedCatalogAsync(ownerAClient, whAClient, "SKU-INV-IMP", 10_000m, 25_000m, 5m);

        var invCsv1 = string.Join("\n",
            "invoice_no,external_ref_id,customer_code,issue_date,due_date,total_amount,paid_amount",
            $"INV-EXT-01,EXT-INV-100,{customerA.Code},2026-12-01,2026-12-16,500000,200000");

        using var stream1 = new MemoryStream(Encoding.UTF8.GetBytes(invCsv1));
        var preview1 = (await (await PostImportPreviewAsync(accAClient, ImportEntityTypes.Invoices, "invoices1.csv", stream1))
            .Content.ReadFromJsonAsync<ImportPreviewDto>(JsonWebOptions))!;
        Assert.Equal(1, preview1.ValidRows);
        Assert.Equal(0, preview1.InvalidRows);

        Assert.Equal(HttpStatusCode.OK, (await accAClient.PostAsJsonAsync($"/api/v1/erp/imports/{preview1.JobId}/confirm", new { })).StatusCode);

        using (var scope = app.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ExecuteImportJob>()
                .ExecuteBatchAsync(tenantA.TenantId, preview1.JobId);
        }

        var invoicesAfter1 = (await accAClient.GetFromJsonAsync<List<InvoiceDto>>("/api/v1/erp/invoices", JsonWebOptions))!;
        var createdInv = Assert.Single(invoicesAfter1);
        Assert.Equal("INV-EXT-01", createdInv.InvoiceNo);
        Assert.Equal(OrderOrigins.ExternalSync, createdInv.Origin);
        Assert.Equal(InvoiceStatuses.PartiallyPaid, createdInv.Status);
        Assert.Equal(200_000m, createdInv.PaidAmount);

        // Re-import with same external_ref_id -> updates paid_amount & status idempotently
        var invCsv2 = string.Join("\n",
            "invoice_no,external_ref_id,customer_code,issue_date,due_date,total_amount,paid_amount",
            $"INV-EXT-01,EXT-INV-100,{customerA.Code},2026-12-01,2026-12-16,500000,500000");

        using var stream2 = new MemoryStream(Encoding.UTF8.GetBytes(invCsv2));
        var preview2 = (await (await PostImportPreviewAsync(accAClient, ImportEntityTypes.Invoices, "invoices2.csv", stream2))
            .Content.ReadFromJsonAsync<ImportPreviewDto>(JsonWebOptions))!;
        Assert.Equal(HttpStatusCode.OK, (await accAClient.PostAsJsonAsync($"/api/v1/erp/imports/{preview2.JobId}/confirm", new { })).StatusCode);

        using (var scope = app.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ExecuteImportJob>()
                .ExecuteBatchAsync(tenantA.TenantId, preview2.JobId);
        }

        var job2 = (await accAClient.GetFromJsonAsync<ImportJobDto>($"/api/v1/erp/imports/{preview2.JobId}", JsonWebOptions))!;
        Assert.Equal(ImportJobStatuses.Completed, job2.Status);
        Assert.Equal(0, job2.InsertedRows);
        Assert.Equal(1, job2.UpdatedRows);

        var invoicesAfter2 = (await accAClient.GetFromJsonAsync<List<InvoiceDto>>("/api/v1/erp/invoices", JsonWebOptions))!;
        var updatedInv = Assert.Single(invoicesAfter2);
        Assert.Equal(InvoiceStatuses.Paid, updatedInv.Status);
        Assert.Equal(500_000m, updatedInv.PaidAmount);

        // Global Query Filter fail-closed verification on ErpDbContext.ImportJobs
        using (var scope = app.Services.CreateScope())
        {
            var tenantContext = scope.ServiceProvider.GetRequiredService<MutableTenantContext>();
            var db = scope.ServiceProvider.GetRequiredService<ErpDbContext>();

            tenantContext.Clear();
            Assert.Empty(await db.ImportJobs.ToListAsync());

            tenantContext.SetContext(tenantB.TenantId, null, WorkspaceRoles.Owner);
            Assert.Empty(await db.ImportJobs.ToListAsync());

            tenantContext.SetContext(tenantA.TenantId, null, WorkspaceRoles.Owner);
            Assert.Equal(2, (await db.ImportJobs.ToListAsync()).Count);
        }
    }

    [Fact]
    public void RlsPoliciesScript_EnablesAndForcesRlsOnImportJobs()
    {
        var scriptPath = Path.Combine(GetRepoRoot(), "database", "scripts", "02_rls_policies.sql");
        Assert.True(File.Exists(scriptPath), $"Missing RLS policies script at {scriptPath}");

        var sql = File.ReadAllText(scriptPath);
        Assert.Matches(new Regex(@"ALTER\s+TABLE\s+import_jobs\s+ENABLE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"ALTER\s+TABLE\s+import_jobs\s+FORCE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"CREATE\s+POLICY\s+\w+\s+ON\s+import_jobs\b", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"GRANT\s+SELECT\s*,\s*INSERT\s*,\s*UPDATE\s*,\s*DELETE\s+ON\b[^\n;]*\bimport_jobs\b[^\n;]*\bTO\s+app_rw_role\s*;", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"REVOKE\s+ALL\s+ON\b[^\n;]*\bimport_jobs\b[^\n;]*\bFROM\b[^\n;]*ai_connector", RegexOptions.IgnoreCase), sql);
    }

    private static async Task<HttpResponseMessage> PostImportPreviewAsync(
        HttpClient client,
        string entityType,
        string fileName,
        Stream fileStream)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(entityType), "entityType");
        var fileContent = new StreamContent(fileStream);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(fileContent, "file", fileName);
        return await client.PostAsync("/api/v1/erp/imports/preview", form);
    }

    private static MemoryStream BuildXlsxStream(string[] headers, object[][] rows)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Sheet1");
        for (var c = 0; c < headers.Length; c++)
        {
            ws.Cell(1, c + 1).Value = headers[c];
        }

        for (var r = 0; r < rows.Length; r++)
        {
            for (var c = 0; c < rows[r].Length; c++)
            {
                ws.Cell(r + 2, c + 1).Value = XLCellValue.FromObject(rows[r][c]);
            }
        }

        var ms = new MemoryStream();
        wb.SaveAs(ms);
        ms.Position = 0;
        return ms;
    }

    private static async Task<(WarehouseDto Warehouse, ProductFinancialDto Product, CustomerDto Customer)> SeedCatalogAsync(
        HttpClient ownerClient,
        HttpClient warehouseClient,
        string sku,
        decimal costPrice,
        decimal salePrice,
        decimal initialQty)
    {
        var warehouses = (await ownerClient.GetFromJsonAsync<List<WarehouseDto>>("/api/v1/erp/warehouses", JsonWebOptions))!;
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
        var product = (await prodResp.Content.ReadFromJsonAsync<ProductFinancialDto>(JsonWebOptions))!;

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
        var customer = (await custResp.Content.ReadFromJsonAsync<CustomerDto>(JsonWebOptions))!;

        return (mainWh, product, customer);
    }

    private sealed record TenantRoleBundle(
        Guid TenantId,
        string OwnerToken,
        string AccountantToken,
        string WarehouseToken,
        string Sales1Token);

    private sealed class ImportTestFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"sme_imp_test_{Guid.NewGuid():N}.db");
        private readonly string _storagePath = Path.Combine(Path.GetTempPath(), $"sme_imp_files_{Guid.NewGuid():N}");
        private readonly string _connectionString;
        private string? _adminToken;

        public ImportTestFactory()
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
            var provisioned = (await provisionResp.Content.ReadFromJsonAsync<ProvisionTenantResponse>(JsonWebOptions))!;

            using var anonClient = CreateClient();
            var ownerAuth = await AcceptInvitationAsync(anonClient, provisioned.OwnerInvitation.InviteToken, "Owner User");
            using var ownerClient = CreateAuthorizedClient(ownerAuth.AccessToken);

            var accToken = await InviteAndAcceptAsync(ownerClient, anonClient, $"acc@{slug}.vn", WorkspaceRoles.Accountant, "Accountant User");
            var whToken = await InviteAndAcceptAsync(ownerClient, anonClient, $"wh@{slug}.vn", WorkspaceRoles.WarehouseManager, "Warehouse User");
            var sales1Token = await InviteAndAcceptAsync(ownerClient, anonClient, $"sales1@{slug}.vn", WorkspaceRoles.SalesStaff, "Sales One");

            return new TenantRoleBundle(
                provisioned.Tenant.Id,
                ownerAuth.AccessToken,
                accToken,
                whToken,
                sales1Token);
        }

        private async Task<string> EnsureAdminTokenAsync()
        {
            const string adminEmail = "imp-platform-admin@sme.local";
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
                    ["ImportStorage:RootPath"] = _storagePath,
                    ["Jwt:Issuer"] = "SmeAssistant",
                    ["Jwt:Audience"] = "SmeAssistant.Client",
                    ["Jwt:SigningKey"] = "TEST_ONLY_SIGNING_KEY_AT_LEAST_32_CHARS_LONG!",
                    ["Jwt:AccessTokenMinutes"] = "15",
                    ["Jwt:RefreshTokenDays"] = "7"
                });
            });
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBackgroundJobClient>();
                services.AddSingleton<IBackgroundJobClient, TestNoOpBackgroundJobClient>();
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

            if (Directory.Exists(_storagePath))
            {
                Directory.Delete(_storagePath, recursive: true);
            }
        }
    }

    private sealed class TestNoOpBackgroundJobClient : IBackgroundJobClient
    {
        public string Create(Job job, IState state) => Guid.NewGuid().ToString("N");

        public bool ChangeState(string jobId, IState state, string expectedState) => true;
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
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
using Microsoft.SemanticKernel;
using SmeAssistant.Modules.AiAgent.Contracts;
using SmeAssistant.Modules.AiAgent.Domain;
using SmeAssistant.Modules.AiAgent.Orchestration;
using SmeAssistant.Modules.AiAgent.Persistence;
using SmeAssistant.Modules.AiAgent.Plugins;
using SmeAssistant.Modules.AiAgent.Sql;
using SmeAssistant.Modules.AnomalyAutomation.Contracts;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.DocumentRag.Contracts;
using SmeAssistant.Modules.DocumentRag.Domain;
using SmeAssistant.Modules.DocumentRag.Jobs;
using SmeAssistant.Modules.DocumentRag.Persistence;
using SmeAssistant.Modules.DocumentRag.Services;
using SmeAssistant.Modules.ErpCore.Contracts;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.Modules.IdentityTenancy.Domain;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.IntegrationTests.Security;

public sealed class EndToEndSecurityRegressionTests
{
    private static readonly JsonSerializerOptions JsonWebOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task SecurityMatrix_TwoTenants_ZeroCrossTenantLeakageAcrossErpRagSqlApprovalsAndAnomalies()
    {
        await using var app = new SecurityRegressionFactory();
        await app.InitializeAsync();

        var minhAn = await app.BootstrapTenantWithAllRolesAsync("Công ty TNHH Minh An", "minh-an");
        var thinhPhat = await app.BootstrapTenantWithAllRolesAsync("Công ty CP Thịnh Phát", "thinh-phat");

        using var maOwner = app.CreateAuthorizedClient(minhAn.OwnerToken);
        using var maWh = app.CreateAuthorizedClient(minhAn.WarehouseToken);
        using var maSales1 = app.CreateAuthorizedClient(minhAn.Sales1Token);

        using var tpOwner = app.CreateAuthorizedClient(thinhPhat.OwnerToken);
        using var tpWh = app.CreateAuthorizedClient(thinhPhat.WarehouseToken);
        using var tpSales1 = app.CreateAuthorizedClient(thinhPhat.Sales1Token);

        // 1. Seed ERP datasets (BuiltInErp orders deduct stock; ExternalSync skips stock deduction & never overwrites BuiltInErp)
        var maErp = await SeedTenantErpAsync(maOwner, maWh, maSales1, "MA", 150_000m, 250_000m, initialStock: 40m, orderQty: 4m);
        var tpErp = await SeedTenantErpAsync(tpOwner, tpWh, tpSales1, "TP", 300_000m, 500_000m, initialStock: 30m, orderQty: 2m);

        // Anti-Goal #2: BuiltInErp deducted stock (40 -> 36). ExternalSync via Minh An API key skips stock deduction & cannot overwrite BuiltInErp.
        var maKeyResp = await maOwner.PostAsJsonAsync("/api/v1/workspace/api-keys", new
        {
            name = "Minh An POS Sync",
            scopes = new[] { ApiSyncScopes.Orders }
        });
        Assert.Equal(HttpStatusCode.Created, maKeyResp.StatusCode);
        var maSyncKey = (await maKeyResp.Content.ReadFromJsonAsync<CreateApiSyncKeyResponse>(JsonWebOptions))!;

        using var maSyncClient = app.CreateApiKeyClient(maSyncKey.PlaintextKey);
        var syncResp = await maSyncClient.PostAsJsonAsync("/api/v1/sync/orders", new
        {
            items = new object[]
            {
                new
                {
                    externalRefId = "POS-MA-EXT-01",
                    orderNo = "POS-MA-001",
                    customerCode = maErp.CustomerCode,
                    warehouseCode = maErp.WarehouseCode,
                    orderDate = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd"),
                    status = "Confirmed",
                    items = new[] { new { sku = maErp.ProductSku, qty = 5m, unitPrice = 250_000m } }
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, syncResp.StatusCode);
        var syncResult = (await syncResp.Content.ReadFromJsonAsync<ExternalSyncBatchResult>(JsonWebOptions))!;
        Assert.Equal(1, syncResult.Inserted);

        // Overwriting a BuiltInErp order via ExternalSync MUST be rejected with 409 Conflict (ORDER_ORIGIN_CONFLICT)
        var conflictResp = await maSyncClient.PostAsJsonAsync("/api/v1/sync/orders", new
        {
            items = new object[]
            {
                new
                {
                    externalRefId = "OVERWRITE-BUILTIN-ATTEMPT",
                    orderNo = maErp.OrderNo,
                    customerCode = maErp.CustomerCode,
                    warehouseCode = maErp.WarehouseCode,
                    orderDate = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd"),
                    status = "Cancelled",
                    items = new[] { new { sku = maErp.ProductSku, qty = 1m, unitPrice = 250_000m } }
                }
            }
        });
        Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);
        var conflictBody = await conflictResp.Content.ReadAsStringAsync();
        Assert.Contains("ORDER_ORIGIN_CONFLICT", conflictBody, StringComparison.Ordinal);

        var maInvAfterSync = (await maOwner.GetFromJsonAsync<List<InventoryBalanceDto>>("/api/v1/erp/inventory", JsonWebOptions))!;
        var maBalance = Assert.Single(maInvAfterSync, b => b.ProductId == maErp.ProductId);
        Assert.Equal(36m, maBalance.QtyOnHand);

        // 2. Seed Document RAG across both tenants with unique tokens
        var maPubDoc = await UploadAndIndexDocxAsync(
            app, minhAn.TenantId, maOwner, "minhan-policy.docx",
            BuildDocxBytes("Chính sách Minh An", "MINHAN_ALPHA_TOKEN điều khoản chiết khấu độc quyền Minh An."),
            "Chính sách Minh An", DocumentTypes.Policy, DocumentAccessLevels.PublicInternal);
        var tpPubDoc = await UploadAndIndexDocxAsync(
            app, thinhPhat.TenantId, tpOwner, "thinhphat-policy.docx",
            BuildDocxBytes("Chính sách Thịnh Phát", "THINHPHAT_OMEGA_TOKEN điều khoản nội bộ Thịnh Phát."),
            "Chính sách Thịnh Phát", DocumentTypes.Policy, DocumentAccessLevels.PublicInternal);

        // 3. Seed Anomalies & Action Proposals in both tenants
        var maAnomalyId = await SeedAnomalyAsync(app, minhAn.TenantId, AnomalyRuleCodes.RevenueDrop, "Sụt giảm doanh thu Minh An", "Owner,Accountant");
        var tpAnomalyId = await SeedAnomalyAsync(app, thinhPhat.TenantId, AnomalyRuleCodes.RevenueDrop, "Sụt giảm doanh thu Thịnh Phát", "Owner,Accountant");

        var maProposalId = await CreateProposalViaServiceAsync(
            app, minhAn.TenantId, ActionTypes.SendDebtReminderEmail,
            "Nhắc nợ Minh An", "Nhắc thanh toán Minh An", """{"to":"kh@minhan.vn","subject":"Nhắc nợ","body":"Thanh toán"}""");
        var tpProposalId = await CreateProposalViaServiceAsync(
            app, thinhPhat.TenantId, ActionTypes.SendDebtReminderEmail,
            "Nhắc nợ Thịnh Phát", "Nhắc thanh toán Thịnh Phát", """{"to":"kh@thinhphat.vn","subject":"Nhắc nợ","body":"Thanh toán"}""");

        // 4. Create Copilot sessions in both tenants
        var maSession = (await (await maOwner.PostAsJsonAsync("/api/v1/copilot/sessions", new { title = "Phiên Minh An" }))
            .Content.ReadFromJsonAsync<ChatSessionDto>(JsonWebOptions))!;
        var tpSession = (await (await tpOwner.PostAsJsonAsync("/api/v1/copilot/sessions", new { title = "Phiên Thịnh Phát" }))
            .Content.ReadFromJsonAsync<ChatSessionDto>(JsonWebOptions))!;

        // 5. Cross-tenant verification: Minh An Owner CANNOT see or mutate ANY Thịnh Phát resource (and vice versa)
        var maProducts = (await maOwner.GetFromJsonAsync<List<ProductFinancialDto>>("/api/v1/erp/products", JsonWebOptions))!;
        Assert.All(maProducts, p => Assert.Equal(minhAn.TenantId, p.TenantId));
        Assert.DoesNotContain(maProducts, p => p.Id == tpErp.ProductId);
        Assert.Equal(HttpStatusCode.NotFound, (await maOwner.GetAsync($"/api/v1/erp/products/{tpErp.ProductId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await maOwner.GetAsync($"/api/v1/erp/orders/{tpErp.OrderId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await maOwner.GetAsync($"/api/v1/erp/invoices/{tpErp.InvoiceId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await maOwner.GetAsync($"/api/v1/erp/contracts/{tpErp.ContractId}")).StatusCode);

        var maDocs = (await maOwner.GetFromJsonAsync<List<DocumentDto>>("/api/v1/documents", JsonWebOptions))!;
        Assert.Contains(maDocs, d => d.Id == maPubDoc.Id);
        Assert.DoesNotContain(maDocs, d => d.Id == tpPubDoc.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await maOwner.GetAsync($"/api/v1/documents/{tpPubDoc.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await maOwner.GetAsync($"/api/v1/documents/{tpPubDoc.Id}/download")).StatusCode);

        // RAG search for Thịnh Phát's secret token from Minh An returns 0 hits
        var maSearchTpResp = await maOwner.PostAsJsonAsync("/api/v1/documents/search", new { query = "THINHPHAT_OMEGA_TOKEN", topK = 6 });
        Assert.Equal(HttpStatusCode.OK, maSearchTpResp.StatusCode);
        var maSearchTpHits = (await maSearchTpResp.Content.ReadFromJsonAsync<List<RagChunkHit>>(JsonWebOptions))!;
        Assert.Empty(maSearchTpHits);

        var tpSearchMaResp = await tpOwner.PostAsJsonAsync("/api/v1/documents/search", new { query = "MINHAN_ALPHA_TOKEN", topK = 6 });
        Assert.Equal(HttpStatusCode.OK, tpSearchMaResp.StatusCode);
        var tpSearchMaHits = (await tpSearchMaResp.Content.ReadFromJsonAsync<List<RagChunkHit>>(JsonWebOptions))!;
        Assert.Empty(tpSearchMaHits);

        // Own tenant RAG search finds own document
        var maSearchOwnHits = (await (await maOwner.PostAsJsonAsync("/api/v1/documents/search", new { query = "MINHAN_ALPHA_TOKEN", topK = 6 }))
            .Content.ReadFromJsonAsync<List<RagChunkHit>>(JsonWebOptions))!;
        Assert.Contains(maSearchOwnHits, h => h.DocumentId == maPubDoc.Id);

        // Approvals cross-tenant isolation
        var maApprovals = (await maOwner.GetFromJsonAsync<List<ApprovalProposalDto>>("/api/v1/approvals", JsonWebOptions))!;
        Assert.All(maApprovals, p => Assert.Equal(minhAn.TenantId, p.TenantId));
        Assert.DoesNotContain(maApprovals, p => p.Id == tpProposalId);
        Assert.Equal(HttpStatusCode.NotFound, (await maOwner.GetAsync($"/api/v1/approvals/{tpProposalId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await maOwner.PostAsJsonAsync($"/api/v1/approvals/{tpProposalId}/approve", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await maOwner.PostAsJsonAsync($"/api/v1/approvals/{tpProposalId}/reject", new { reason = "Cross-tenant test" })).StatusCode);
        Assert.Contains(maApprovals, p => p.Id == maProposalId);

        // Anomalies & Dashboard cross-tenant isolation
        var maAnomalies = (await maOwner.GetFromJsonAsync<List<AnomalyDto>>("/api/v1/anomalies", JsonWebOptions))!;
        Assert.All(maAnomalies, a => Assert.Equal(minhAn.TenantId, a.TenantId));
        Assert.DoesNotContain(maAnomalies, a => a.Id == tpAnomalyId);
        Assert.Contains(maAnomalies, a => a.Id == maAnomalyId);
        Assert.Equal(HttpStatusCode.NotFound, (await maOwner.PostAsync($"/api/v1/anomalies/{tpAnomalyId}/acknowledge", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await maOwner.PostAsync($"/api/v1/anomalies/{tpAnomalyId}/resolve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await maOwner.PostAsJsonAsync($"/api/v1/anomalies/{tpAnomalyId}/snooze", new { days = 7 })).StatusCode);

        var tpSummary = (await tpOwner.GetFromJsonAsync<DashboardSummaryDto>("/api/v1/dashboard/summary", JsonWebOptions))!;
        Assert.Equal(thinhPhat.TenantId, tpSummary.TenantId);
        Assert.Equal(1_000_000m, tpSummary.Revenue30d); // 2 * 500,000 (BuiltInErp) — zero Minh An revenue leaked!

        // Copilot session cross-tenant isolation
        Assert.Equal(HttpStatusCode.NotFound, (await maOwner.GetAsync($"/api/v1/copilot/sessions/{tpSession.Id}/messages")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await tpOwner.GetAsync($"/api/v1/copilot/sessions/{maSession.Id}/messages")).StatusCode);

        // Text-to-SQL cross-tenant isolation
        using (var scope = app.Services.CreateScope())
        {
            var tenantCtx = (MutableTenantContext)scope.ServiceProvider.GetRequiredService<ITenantContext>();
            var executor = scope.ServiceProvider.GetRequiredService<ISafeTextToSqlExecutor>();

            tenantCtx.SetContext(minhAn.TenantId, minhAn.OwnerUserId, WorkspaceRoles.Owner);
            var sqlMa = await executor.ExecuteAsync("Doanh thu Minh An", "SELECT SUM(total_revenue) AS rev FROM vw_revenue_daily");
            Assert.Equal(AiQueryLogStatuses.Succeeded, sqlMa.Status);
            // BuiltInErp order (4 * 250k = 1,000,000) + ExternalSync order (5 * 250k = 1,250,000) = 2,250,000
            Assert.Equal(2_250_000m, Convert.ToDecimal(Assert.Single(sqlMa.Rows)["rev"]));

            tenantCtx.SetContext(thinhPhat.TenantId, thinhPhat.OwnerUserId, WorkspaceRoles.Owner);
            var sqlTp = await executor.ExecuteAsync("Doanh thu Thịnh Phát", "SELECT SUM(total_revenue) AS rev FROM vw_revenue_daily");
            Assert.Equal(AiQueryLogStatuses.Succeeded, sqlTp.Status);
            Assert.Equal(1_000_000m, Convert.ToDecimal(Assert.Single(sqlTp.Rows)["rev"]));
        }
    }

    [Fact]
    public async Task SecurityMatrix_FourRoles_EnforcesExactBoundariesAcrossErpRagTextToSqlAndApprovals()
    {
        await using var app = new SecurityRegressionFactory();
        await app.InitializeAsync();

        var tenant = await app.BootstrapTenantWithAllRolesAsync("Công ty TNHH Minh An", "minh-an-rbac");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        using var accClient = app.CreateAuthorizedClient(tenant.AccountantToken);
        using var whClient = app.CreateAuthorizedClient(tenant.WarehouseToken);
        using var sales1Client = app.CreateAuthorizedClient(tenant.Sales1Token);
        using var sales2Client = app.CreateAuthorizedClient(tenant.Sales2Token);

        // Seed ERP data (including separate orders for Sales1 & Sales2)
        var erp = await SeedTenantErpAsync(ownerClient, whClient, sales1Client, "RBAC", 120_000m, 200_000m, initialStock: 50m, orderQty: 3m);
        var sales2OrderResp = await sales2Client.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            customerId = erp.CustomerId,
            warehouseId = erp.WarehouseId,
            orderDate = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd"),
            items = new[] { new { productId = erp.ProductId, qty = 2m, unitPrice = 200_000m } }
        });
        Assert.Equal(HttpStatusCode.Created, sales2OrderResp.StatusCode);
        var sales2Order = (await sales2OrderResp.Content.ReadFromJsonAsync<OrderSalesRepDto>(JsonWebOptions))!;
        Assert.Equal(HttpStatusCode.OK, (await sales2Client.PostAsync($"/api/v1/erp/orders/{sales2Order.Id}/confirm", null)).StatusCode);

        // Create a manual PurchaseRequest so WarehouseManager/Owner can read PRs
        var prCreateResp = await whClient.PostAsJsonAsync("/api/v1/erp/purchase-requests", new
        {
            warehouseId = erp.WarehouseId,
            supplierId = erp.SupplierId,
            notes = "Nhập bổ sung định kỳ",
            items = new[] { new { productId = erp.ProductId, qtyRequested = 10m } }
        });
        Assert.Equal(HttpStatusCode.Created, prCreateResp.StatusCode);

        // Seed 5 documents covering all 5 ACL levels
        const string sharedTag = "QUYDINH_RBAC_2026";
        var docPublic = await UploadAndIndexDocxAsync(app, tenant.TenantId, ownerClient, "public.docx",
            BuildDocxBytes("Quy định chung", $"{sharedTag} hướng dẫn làm việc công khai nội bộ."),
            "Public Policy", DocumentTypes.Policy, DocumentAccessLevels.PublicInternal);
        var docSales = await UploadAndIndexDocxAsync(app, tenant.TenantId, ownerClient, "sales.docx",
            BuildDocxBytes("Bảng giá Sales", $"{sharedTag} chính sách hoa hồng phòng kinh doanh."),
            "Sales Playbook", DocumentTypes.Sop, DocumentAccessLevels.Sales);
        var docWarehouse = await UploadAndIndexDocxAsync(app, tenant.TenantId, ownerClient, "warehouse.docx",
            BuildDocxBytes("Quy trình Kho", $"{sharedTag} hướng dẫn kiểm kê và xuất nhập kho."),
            "Warehouse SOP", DocumentTypes.Sop, DocumentAccessLevels.Warehouse);
        var docFinance = await UploadAndIndexDocxAsync(app, tenant.TenantId, ownerClient, "finance.docx",
            BuildDocxBytes("Báo cáo Kế toán", $"{sharedTag} số liệu công nợ thuế và giá vốn tài chính."),
            "Finance Report", DocumentTypes.Contract, DocumentAccessLevels.Finance);
        var docExec = await UploadAndIndexDocxAsync(app, tenant.TenantId, ownerClient, "exec.docx",
            BuildDocxBytes("Nghị quyết M&A", $"{sharedTag} kế hoạch mua bán sáp nhập tuyệt mật ban điều hành."),
            "Executive Secret", DocumentTypes.Contract, DocumentAccessLevels.ExecutiveConfidential);

        // Seed Anomalies across all rule categories
        await SeedAnomalyAsync(app, tenant.TenantId, AnomalyRuleCodes.RevenueDrop, "Cảnh báo doanh thu", "Owner,Accountant");
        await SeedAnomalyAsync(app, tenant.TenantId, AnomalyRuleCodes.InvoiceOverdue, "Cảnh báo quá hạn", "Owner,Accountant");
        await SeedAnomalyAsync(app, tenant.TenantId, AnomalyRuleCodes.LowStock, "Cảnh báo tồn thấp", "Owner,WarehouseManager");
        await SeedAnomalyAsync(app, tenant.TenantId, AnomalyRuleCodes.DeadStock, "Cảnh báo tồn chậm", "Owner,WarehouseManager");

        // Seed Approvals across all action types & escalation tiers (tenant warehousePrMaxQtyLimit = 50)
        var prLowId = await CreateProposalViaServiceAsync(app, tenant.TenantId, ActionTypes.CreatePurchaseRequest,
            "PR nhỏ (<=50)", "Đề xuất nhập 15 chiếc",
            JsonSerializer.Serialize(new
            {
                warehouseId = erp.WarehouseId,
                supplierId = erp.SupplierId,
                estimatedAmount = 1_800_000m,
                items = new[] { new { productId = erp.ProductId, sku = erp.ProductSku, qtyRequested = 15m, unitCost = 120_000m, lineTotal = 1_800_000m } }
            }));
        var prHighId = await CreateProposalViaServiceAsync(app, tenant.TenantId, ActionTypes.CreatePurchaseRequest,
            "PR lớn (>50, escalated)", "Đề xuất nhập 120 chiếc",
            JsonSerializer.Serialize(new
            {
                warehouseId = erp.WarehouseId,
                supplierId = erp.SupplierId,
                estimatedAmount = 14_400_000m,
                items = new[] { new { productId = erp.ProductId, sku = erp.ProductSku, qtyRequested = 120m, unitCost = 120_000m, lineTotal = 14_400_000m } }
            }));
        var debtProposalId = await CreateProposalViaServiceAsync(app, tenant.TenantId, ActionTypes.SendDebtReminderEmail,
            "Nhắc nợ hóa đơn", "Nhắc thanh toán hóa đơn quá hạn",
            """{"to":"kh@minhan.vn","subject":"Nhắc thanh toán","body":"Kính gửi quý khách"}""");
        var renewalProposalId = await CreateProposalViaServiceAsync(app, tenant.TenantId, ActionTypes.SendContractRenewalEmail,
            "Gia hạn hợp đồng", "Đề xuất gia hạn hợp đồng sắp hết hạn",
            """{"to":"doitac@minhan.vn","subject":"Gia hạn hợp đồng","body":"Kính gửi đối tác"}""");

        // =====================================================================
        // ROLE 1: SalesStaff — ZERO cost/profit/finance data across all layers
        // =====================================================================
        var salesProdJson = await sales1Client.GetStringAsync("/api/v1/erp/products");
        AssertNoCostOrProfitFields(salesProdJson);
        var salesProdDetailJson = await sales1Client.GetStringAsync($"/api/v1/erp/products/{erp.ProductId}");
        AssertNoCostOrProfitFields(salesProdDetailJson);

        var salesOrdersJson = await sales1Client.GetStringAsync("/api/v1/erp/orders");
        AssertNoCostOrProfitFields(salesOrdersJson);
        var salesOrders = JsonSerializer.Deserialize<List<OrderSalesRepDto>>(salesOrdersJson, JsonWebOptions)!;
        Assert.Contains(salesOrders, o => o.Id == erp.OrderId);
        Assert.DoesNotContain(salesOrders, o => o.Id == sales2Order.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await sales1Client.GetAsync("/api/v1/erp/invoices")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sales1Client.GetAsync("/api/v1/erp/contracts")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sales1Client.GetAsync("/api/v1/erp/purchase-requests")).StatusCode);

        var salesRagHits = (await (await sales1Client.PostAsJsonAsync("/api/v1/documents/search", new { query = sharedTag, topK = 8 }))
            .Content.ReadFromJsonAsync<List<RagChunkHit>>(JsonWebOptions))!;
        Assert.Contains(salesRagHits, h => h.DocumentId == docPublic.Id);
        Assert.Contains(salesRagHits, h => h.DocumentId == docSales.Id);
        Assert.DoesNotContain(salesRagHits, h => h.DocumentId == docWarehouse.Id || h.DocumentId == docFinance.Id || h.DocumentId == docExec.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await sales1Client.GetAsync($"/api/v1/documents/{docFinance.Id}/download")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sales1Client.GetAsync($"/api/v1/documents/{docExec.Id}")).StatusCode);

        var salesAnomalies = (await sales1Client.GetFromJsonAsync<List<AnomalyDto>>("/api/v1/anomalies", JsonWebOptions))!;
        Assert.Empty(salesAnomalies);

        var salesApprovals = (await sales1Client.GetFromJsonAsync<List<ApprovalProposalDto>>("/api/v1/approvals", JsonWebOptions))!;
        Assert.Empty(salesApprovals);
        Assert.Equal(HttpStatusCode.Forbidden, (await sales1Client.PostAsJsonAsync($"/api/v1/approvals/{prLowId}/approve", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sales1Client.PostAsJsonAsync($"/api/v1/approvals/{debtProposalId}/approve", new { })).StatusCode);

        // =====================================================================
        // ROLE 2: WarehouseManager — ZERO cost/revenue/profit fields anywhere
        // =====================================================================
        var whProdJson = await whClient.GetStringAsync("/api/v1/erp/products");
        AssertNoCostOrRevenueOrProfitFields(whProdJson);
        var whOrdersJson = await whClient.GetStringAsync("/api/v1/erp/orders");
        AssertNoCostOrRevenueOrProfitFields(whOrdersJson);
        Assert.DoesNotContain("unitPrice", whOrdersJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("totalAmount", whOrdersJson, StringComparison.OrdinalIgnoreCase);
        var whPrsJson = await whClient.GetStringAsync("/api/v1/erp/purchase-requests");
        AssertNoCostOrRevenueOrProfitFields(whPrsJson);
        Assert.Equal(HttpStatusCode.Forbidden, (await whClient.GetAsync("/api/v1/erp/invoices")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await whClient.GetAsync("/api/v1/erp/contracts")).StatusCode);

        var whRagHits = (await (await whClient.PostAsJsonAsync("/api/v1/documents/search", new { query = sharedTag, topK = 8 }))
            .Content.ReadFromJsonAsync<List<RagChunkHit>>(JsonWebOptions))!;
        Assert.Contains(whRagHits, h => h.DocumentId == docPublic.Id);
        Assert.Contains(whRagHits, h => h.DocumentId == docWarehouse.Id);
        Assert.DoesNotContain(whRagHits, h => h.DocumentId == docSales.Id || h.DocumentId == docFinance.Id || h.DocumentId == docExec.Id);

        var whAnomalies = (await whClient.GetFromJsonAsync<List<AnomalyDto>>("/api/v1/anomalies", JsonWebOptions))!;
        Assert.NotEmpty(whAnomalies);
        Assert.All(whAnomalies, a => Assert.True(a.RuleCode is AnomalyRuleCodes.LowStock or AnomalyRuleCodes.DeadStock));

        var whSummary = (await whClient.GetFromJsonAsync<DashboardSummaryDto>("/api/v1/dashboard/summary", JsonWebOptions))!;
        Assert.Null(whSummary.Revenue30d);
        Assert.Null(whSummary.OrdersCount30d);
        Assert.Null(whSummary.OverdueInvoicesCount);
        Assert.Null(whSummary.OverdueAmount);
        Assert.Null(whSummary.ExpiringContractsCount);

        var whApprovalsJson = await whClient.GetStringAsync("/api/v1/approvals");
        AssertNoCostOrRevenueOrProfitFields(whApprovalsJson);
        var whApprovals = JsonSerializer.Deserialize<List<ApprovalProposalDto>>(whApprovalsJson, JsonWebOptions)!;
        Assert.Contains(whApprovals, p => p.Id == prLowId && !p.IsEscalated);
        Assert.Contains(whApprovals, p => p.Id == prHighId && p.IsEscalated);
        Assert.DoesNotContain(whApprovals, p => p.Id == debtProposalId || p.Id == renewalProposalId);
        Assert.Equal(HttpStatusCode.Forbidden, (await whClient.PostAsJsonAsync($"/api/v1/approvals/{prHighId}/approve", new { })).StatusCode);

        // =====================================================================
        // ROLE 3: Accountant — Finance access, BLOCKED from SendContractRenewalEmail & ExecutiveConfidential
        // =====================================================================
        Assert.Contains("costPrice", await accClient.GetStringAsync("/api/v1/erp/products"), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await accClient.GetAsync("/api/v1/erp/invoices")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await accClient.GetAsync("/api/v1/erp/contracts")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await accClient.PostAsJsonAsync("/api/v1/erp/products", new { sku = "X", name = "X", unit = "C", salePrice = 1m })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await accClient.PostAsJsonAsync("/api/v1/erp/purchase-requests", new { warehouseId = erp.WarehouseId, items = Array.Empty<object>() })).StatusCode);

        var accRagHits = (await (await accClient.PostAsJsonAsync("/api/v1/documents/search", new { query = sharedTag, topK = 8 }))
            .Content.ReadFromJsonAsync<List<RagChunkHit>>(JsonWebOptions))!;
        Assert.Contains(accRagHits, h => h.DocumentId == docPublic.Id);
        Assert.Contains(accRagHits, h => h.DocumentId == docFinance.Id);
        Assert.DoesNotContain(accRagHits, h => h.DocumentId == docSales.Id || h.DocumentId == docWarehouse.Id || h.DocumentId == docExec.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await accClient.GetAsync($"/api/v1/documents/{docExec.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await accClient.GetAsync($"/api/v1/documents/{docExec.Id}/download")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await accClient.GetAsync($"/api/v1/documents/{docExec.Id}/contract-suggestion")).StatusCode);

        var accAnomalies = (await accClient.GetFromJsonAsync<List<AnomalyDto>>("/api/v1/anomalies", JsonWebOptions))!;
        Assert.All(accAnomalies, a => Assert.True(a.RuleCode is AnomalyRuleCodes.RevenueDrop or AnomalyRuleCodes.InvoiceOverdue or AnomalyRuleCodes.ContractExpiring));

        var accApprovals = (await accClient.GetFromJsonAsync<List<ApprovalProposalDto>>("/api/v1/approvals", JsonWebOptions))!;
        Assert.Contains(accApprovals, p => p.Id == debtProposalId);
        Assert.DoesNotContain(accApprovals, p => p.Id == renewalProposalId || p.Id == prLowId);
        Assert.Equal(HttpStatusCode.Forbidden, (await accClient.GetAsync($"/api/v1/approvals/{renewalProposalId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await accClient.PostAsJsonAsync($"/api/v1/approvals/{renewalProposalId}/approve", new { })).StatusCode);

        // =====================================================================
        // ROLE 4: Owner — Full access across all 5 doc levels, all proposals, audit logs
        // =====================================================================
        var ownerRagHits = (await (await ownerClient.PostAsJsonAsync("/api/v1/documents/search", new { query = sharedTag, topK = 8 }))
            .Content.ReadFromJsonAsync<List<RagChunkHit>>(JsonWebOptions))!;
        Assert.Equal(5, ownerRagHits.Select(h => h.DocumentId).Distinct().Count());
        Assert.Equal(HttpStatusCode.OK, (await ownerClient.GetAsync($"/api/v1/documents/{docExec.Id}/download")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ownerClient.GetAsync($"/api/v1/approvals/{renewalProposalId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ownerClient.GetAsync("/api/v1/audit-logs")).StatusCode);

        // =====================================================================
        // Text-to-SQL RBAC Matrix across all 4 roles
        // =====================================================================
        using var scope = app.Services.CreateScope();
        var tenantCtx = (MutableTenantContext)scope.ServiceProvider.GetRequiredService<ITenantContext>();
        var executor = scope.ServiceProvider.GetRequiredService<ISafeTextToSqlExecutor>();

        // SalesStaff
        tenantCtx.SetContext(tenant.TenantId, tenant.Sales1UserId, WorkspaceRoles.SalesStaff);
        var sOrdersSql = await executor.ExecuteAsync("Đơn của tôi", "SELECT * FROM vw_my_sales_orders");
        Assert.Equal(AiQueryLogStatuses.Succeeded, sOrdersSql.Status);
        Assert.Equal(erp.OrderNo, Assert.Single(sOrdersSql.Rows)["order_no"]?.ToString());
        AssertNoCostOrProfitFields(string.Join(",", sOrdersSql.Columns));

        var sCatalogSql = await executor.ExecuteAsync("Bảng giá", "SELECT * FROM vw_product_catalog_stock");
        Assert.Equal(AiQueryLogStatuses.Succeeded, sCatalogSql.Status);
        AssertNoCostOrProfitFields(string.Join(",", sCatalogSql.Columns));

        Assert.Equal(AiQueryLogStatuses.GuardrailBlocked, (await executor.ExecuteAsync("Margin", "SELECT * FROM vw_profit_margin")).Status);
        Assert.Equal(AiQueryLogStatuses.GuardrailBlocked, (await executor.ExecuteAsync("Revenue", "SELECT * FROM vw_revenue_daily")).Status);
        Assert.Equal(AiQueryLogStatuses.GuardrailBlocked, (await executor.ExecuteAsync("Base table", "SELECT * FROM users")).Status);

        // WarehouseManager
        tenantCtx.SetContext(tenant.TenantId, tenant.WarehouseUserId, WorkspaceRoles.WarehouseManager);
        var wInvSql = await executor.ExecuteAsync("Tồn kho", "SELECT * FROM vw_inventory_health");
        Assert.Equal(AiQueryLogStatuses.Succeeded, wInvSql.Status);
        AssertNoCostOrRevenueOrProfitFields(string.Join(",", wInvSql.Columns));

        var wVelSql = await executor.ExecuteAsync("Tốc độ bán", "SELECT * FROM vw_product_velocity");
        Assert.Equal(AiQueryLogStatuses.Succeeded, wVelSql.Status);
        AssertNoCostOrRevenueOrProfitFields(string.Join(",", wVelSql.Columns));

        Assert.Equal(AiQueryLogStatuses.GuardrailBlocked, (await executor.ExecuteAsync("Revenue", "SELECT * FROM vw_revenue_daily")).Status);
        Assert.Equal(AiQueryLogStatuses.GuardrailBlocked, (await executor.ExecuteAsync("Margin", "SELECT * FROM vw_profit_margin")).Status);

        // Accountant
        tenantCtx.SetContext(tenant.TenantId, tenant.AccountantUserId, WorkspaceRoles.Accountant);
        Assert.Equal(AiQueryLogStatuses.Succeeded, (await executor.ExecuteAsync("Doanh thu", "SELECT * FROM vw_revenue_daily")).Status);
        Assert.Equal(AiQueryLogStatuses.Succeeded, (await executor.ExecuteAsync("Công nợ", "SELECT * FROM vw_ar_aging")).Status);
        Assert.Equal(AiQueryLogStatuses.GuardrailBlocked, (await executor.ExecuteAsync("Sales by rep", "SELECT * FROM vw_sales_by_rep")).Status);
        Assert.Equal(AiQueryLogStatuses.GuardrailBlocked, (await executor.ExecuteAsync("Warehouse", "SELECT * FROM vw_inventory_health")).Status);

        // Owner
        tenantCtx.SetContext(tenant.TenantId, tenant.OwnerUserId, WorkspaceRoles.Owner);
        Assert.Equal(AiQueryLogStatuses.Succeeded, (await executor.ExecuteAsync("Sales by rep", "SELECT * FROM vw_sales_by_rep")).Status);
    }

    [Fact]
    public async Task SecurityMatrix_AiAgent_HasZeroDirectWriteToolsAndNeverHallucinatesOnEmptyRag()
    {
        // 1. Inspect AI Agent plugins assembly: ZERO direct ERP/email write tools may exist
        var pluginTypes = typeof(AgentOrchestrator).Assembly
            .GetTypes()
            .Where(t => t.Namespace == "SmeAssistant.Modules.AiAgent.Plugins" && t.IsPublic && !t.IsAbstract)
            .ToList();

        var kernelFunctions = pluginTypes
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            .Select(m => m.GetCustomAttribute<KernelFunctionAttribute>())
            .Where(attr => attr is not null)
            .Select(attr => attr!.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            new[]
            {
                "build_chart_spec",
                "create_action_proposal",
                "get_active_anomalies",
                "query_business_metrics",
                "search_internal_documents"
            },
            kernelFunctions);

        // 2. End-to-end Copilot turn: proposal tool ONLY creates PendingApproval (zero ERP write),
        //    and empty/unauthorized RAG returns explicit NoInfoFoundMessage with 0 citations.
        var scriptedLlm = new SecurityRegressionAgentLlmClient();
        await using var app = new SecurityRegressionFactory(services =>
        {
            services.RemoveAll<IAgentLlmClient>();
            services.AddSingleton<IAgentLlmClient>(scriptedLlm);
        });
        await app.InitializeAsync();

        var tenant = await app.BootstrapTenantWithAllRolesAsync("Agent Security Co", "agent-security-co");
        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        using var whClient = app.CreateAuthorizedClient(tenant.WarehouseToken);
        using var salesClient = app.CreateAuthorizedClient(tenant.Sales1Token);

        var erp = await SeedTenantErpAsync(ownerClient, whClient, salesClient, "AG", 100_000m, 160_000m, initialStock: 25m, orderQty: 2m);
        await UploadAndIndexDocxAsync(app, tenant.TenantId, ownerClient, "exec-only.docx",
            BuildDocxBytes("Nghị quyết Hội đồng quản trị", "MA_MERGER_2027 kế hoạch sáp nhập bảo mật."),
            "Board Resolution", DocumentTypes.Policy, DocumentAccessLevels.ExecutiveConfidential);

        // Turn A (Owner): Agent requests CreatePurchaseRequest proposal -> strictly PendingApproval, 0 PRs in ERP!
        var ownerSession = (await (await ownerClient.PostAsJsonAsync("/api/v1/copilot/sessions", new { title = "Agent Proposal Test" }))
            .Content.ReadFromJsonAsync<ChatSessionDto>(JsonWebOptions))!;

        var proposalFrames = await SendStreamAndParseSseAsync(
            ownerClient,
            $"/api/v1/copilot/sessions/{ownerSession.Id}/messages/stream",
            new { message = "CREATE_PROPOSAL_TEST" });

        var proposalFrame = Assert.Single(proposalFrames, f => f.Event == "proposal");
        using (var propDoc = JsonDocument.Parse(proposalFrame.Data))
        {
            Assert.Equal("PendingApproval", propDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal("CreatePurchaseRequest", propDoc.RootElement.GetProperty("actionType").GetString());
        }

        // ERP PurchaseRequests MUST still be empty (no direct ERP write!)
        var prsBeforeApproval = (await ownerClient.GetFromJsonAsync<List<PurchaseRequestFinancialDto>>("/api/v1/erp/purchase-requests", JsonWebOptions))!;
        Assert.Empty(prsBeforeApproval);

        // Inventory must remain 23 (25 - 2 from BuiltInErp order)
        var invBeforeApproval = (await ownerClient.GetFromJsonAsync<List<InventoryBalanceDto>>("/api/v1/erp/inventory", JsonWebOptions))!;
        Assert.Equal(23m, Assert.Single(invBeforeApproval, b => b.ProductId == erp.ProductId).QtyOnHand);

        // Turn B (SalesStaff): queries unanswerable topic AND ExecutiveConfidential secret -> 0 RAG hits, 0 citations, explicit NoInfo directive
        var salesSession = (await (await salesClient.PostAsJsonAsync("/api/v1/copilot/sessions", new { title = "Empty RAG Test" }))
            .Content.ReadFromJsonAsync<ChatSessionDto>(JsonWebOptions))!;

        var emptyRagFrames = await SendStreamAndParseSseAsync(
            salesClient,
            $"/api/v1/copilot/sessions/{salesSession.Id}/messages/stream",
            new { message = "EMPTY_RAG_TEST" });

        Assert.DoesNotContain(emptyRagFrames, f => f.Event == "citations");
        var replyTokens = string.Concat(emptyRagFrames.Where(f => f.Event == "token")
            .Select(f => JsonDocument.Parse(f.Data).RootElement.GetProperty("text").GetString()));
        Assert.Contains(SearchInternalDocumentsPlugin.NoInfoFoundMessage, replyTokens, StringComparison.Ordinal);

        Assert.Contains(scriptedLlm.CapturedToolOutputs, t =>
            t.Contains("<internal_document_context status=\"empty\">", StringComparison.Ordinal) &&
            t.Contains(SearchInternalDocumentsPlugin.NoInfoFoundMessage, StringComparison.Ordinal));
    }

    [Fact]
    public async Task DashboardSummary_ForSalesStaff_OnlyIncludesOwnOrdersAndNeverLeaksOtherRepsRevenue()
    {
        await using var app = new SecurityRegressionFactory();
        await app.InitializeAsync();

        var tenant = await app.BootstrapTenantWithAllRolesAsync("Dashboard Sales Isolation", "dash-sales-iso");
        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        using var whClient = app.CreateAuthorizedClient(tenant.WarehouseToken);
        using var sales1Client = app.CreateAuthorizedClient(tenant.Sales1Token);
        using var sales2Client = app.CreateAuthorizedClient(tenant.Sales2Token);

        // Sales1 creates & confirms 1 order worth 4 * 250_000 = 1_000_000 VND
        var erp = await SeedTenantErpAsync(ownerClient, whClient, sales1Client, "DS1", 150_000m, 250_000m, initialStock: 50m, orderQty: 4m);

        // Sales2 creates & confirms 1 order worth 10 * 250_000 = 2_500_000 VND
        var order2Resp = await sales2Client.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            orderNo = "SO-DS2-01",
            customerId = erp.CustomerId,
            warehouseId = erp.WarehouseId,
            orderDate = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd"),
            items = new[] { new { productId = erp.ProductId, qty = 10m, unitPrice = 250_000m } }
        });
        order2Resp.EnsureSuccessStatusCode();
        var order2 = (await order2Resp.Content.ReadFromJsonAsync<OrderSalesRepDto>(JsonWebOptions))!;
        var confirm2Resp = await sales2Client.PostAsync($"/api/v1/erp/orders/{order2.Id}/confirm", null);
        confirm2Resp.EnsureSuccessStatusCode();

        // Owner sees company-wide 30d metrics: 2 orders, 3_500_000 VND
        var ownerSummary = (await ownerClient.GetFromJsonAsync<DashboardSummaryDto>("/api/v1/dashboard/summary", JsonWebOptions))!;
        Assert.Equal(2, ownerSummary.OrdersCount30d);
        Assert.Equal(3_500_000m, ownerSummary.Revenue30d);

        // Sales1 ONLY sees their own 1 order (1_000_000 VND)
        var sales1Summary = (await sales1Client.GetFromJsonAsync<DashboardSummaryDto>("/api/v1/dashboard/summary", JsonWebOptions))!;
        Assert.Equal(1, sales1Summary.OrdersCount30d);
        Assert.Equal(1_000_000m, sales1Summary.Revenue30d);

        // Sales2 ONLY sees their own 1 order (2_500_000 VND)
        var sales2Summary = (await sales2Client.GetFromJsonAsync<DashboardSummaryDto>("/api/v1/dashboard/summary", JsonWebOptions))!;
        Assert.Equal(1, sales2Summary.OrdersCount30d);
        Assert.Equal(2_500_000m, sales2Summary.Revenue30d);
    }

    private sealed class SecurityRegressionAgentLlmClient : IAgentLlmClient
    {
        public List<string> CapturedToolOutputs { get; } = [];

        public async IAsyncEnumerable<AgentLlmStreamChunk> StreamTurnAsync(
            IReadOnlyList<AgentLlmMessage> messages,
            Kernel kernel,
            bool allowToolCalls,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var toolMsg in messages.Where(m => m.Role == "tool" && !string.IsNullOrEmpty(m.Content)))
            {
                if (!CapturedToolOutputs.Contains(toolMsg.Content!, StringComparer.Ordinal))
                {
                    CapturedToolOutputs.Add(toolMsg.Content!);
                }
            }

            var userPrompt = messages.LastOrDefault(m => m.Role == "user")?.Content ?? string.Empty;
            var toolResponses = messages.Where(m => m.Role == "tool").ToList();

            if (allowToolCalls && toolResponses.Count == 0)
            {
                if (userPrompt.Contains("CREATE_PROPOSAL_TEST", StringComparison.Ordinal))
                {
                    yield return new AgentLlmStreamChunk(ToolCalls:
                    [
                        new AgentToolCallRequest(
                            "call_prop_1",
                            "CreateActionProposal",
                            "create_action_proposal",
                            new Dictionary<string, object?>
                            {
                                ["actionType"] = "CreatePurchaseRequest",
                                ["title"] = "Đề xuất nhập bổ sung hàng",
                                ["summary"] = "Chờ Owner hoặc Quản lý kho phê duyệt",
                                ["payloadJson"] = """{"sku":"AG-SKU-01","qtyRequested":20}"""
                            })
                    ]);
                    yield break;
                }

                if (userPrompt.Contains("EMPTY_RAG_TEST", StringComparison.Ordinal))
                {
                    yield return new AgentLlmStreamChunk(ToolCalls:
                    [
                        new AgentToolCallRequest(
                            "call_rag_empty",
                            "SearchInternalDocuments",
                            "search_internal_documents",
                            new Dictionary<string, object?>
                            {
                                ["query"] = "MA_MERGER_2027 cổ phiếu IPO HOSE",
                                ["topK"] = 6
                            })
                    ]);
                    yield break;
                }
            }

            var text = toolResponses.Any(t => t.Content?.Contains(SearchInternalDocumentsPlugin.NoInfoFoundMessage, StringComparison.Ordinal) == true)
                ? SearchInternalDocumentsPlugin.NoInfoFoundMessage
                : "Đã tạo đề xuất chờ phê duyệt (PendingApproval).";

            yield return new AgentLlmStreamChunk(
                TextDelta: text,
                PromptTokens: 50,
                CompletionTokens: 20,
                ModelName: "security-regression-scripted");
            await Task.CompletedTask;
        }
    }

    private static void AssertNoCostOrProfitFields(string raw)
    {
        foreach (var forbidden in new[] { "costPrice", "cost_price", "unitCost", "unit_cost", "totalCost", "total_cost", "gross_profit", "margin_pct" })
        {
            Assert.DoesNotContain(forbidden, raw, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void AssertNoCostOrRevenueOrProfitFields(string raw)
    {
        AssertNoCostOrProfitFields(raw);
        foreach (var forbidden in new[] { "estimatedAmount", "estimated_amount", "lineTotal", "line_total", "revenue", "total_revenue", "profit" })
        {
            Assert.DoesNotContain(forbidden, raw, StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed record SeededErpBundle(
        Guid WarehouseId,
        string WarehouseCode,
        Guid ProductId,
        string ProductSku,
        Guid CustomerId,
        string CustomerCode,
        Guid SupplierId,
        Guid OrderId,
        string OrderNo,
        Guid InvoiceId,
        Guid ContractId);

    private static async Task<SeededErpBundle> SeedTenantErpAsync(
        HttpClient ownerClient,
        HttpClient whClient,
        HttpClient salesClient,
        string prefix,
        decimal costPrice,
        decimal salePrice,
        decimal initialStock,
        decimal orderQty)
    {
        var whResp = await whClient.PostAsJsonAsync("/api/v1/erp/warehouses", new
        {
            code = $"WH-{prefix}",
            name = $"Kho {prefix}",
            isDefault = true
        });
        whResp.EnsureSuccessStatusCode();
        var wh = (await whResp.Content.ReadFromJsonAsync<WarehouseDto>(JsonWebOptions))!;

        var prodResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/products", new
        {
            sku = $"{prefix}-SKU-01",
            name = $"Sản phẩm {prefix}",
            category = "Thiết bị",
            unit = "Chiếc",
            costPrice,
            salePrice,
            reorderPoint = 5m,
            leadTimeDays = 7
        });
        prodResp.EnsureSuccessStatusCode();
        var prod = (await prodResp.Content.ReadFromJsonAsync<ProductFinancialDto>(JsonWebOptions))!;

        var adjResp = await whClient.PostAsJsonAsync("/api/v1/erp/inventory/adjustments", new
        {
            warehouseId = wh.Id,
            productId = prod.Id,
            qtyDelta = initialStock
        });
        adjResp.EnsureSuccessStatusCode();

        var custResp = await salesClient.PostAsJsonAsync("/api/v1/erp/customers", new
        {
            code = $"KH-{prefix}",
            name = $"Khách hàng {prefix}",
            email = $"kh@{prefix.ToLowerInvariant()}.vn",
            segment = "B2B"
        });
        custResp.EnsureSuccessStatusCode();
        var cust = (await custResp.Content.ReadFromJsonAsync<CustomerDto>(JsonWebOptions))!;

        var supResp = await whClient.PostAsJsonAsync("/api/v1/erp/suppliers", new
        {
            code = $"NCC-{prefix}",
            name = $"Nhà cung cấp {prefix}",
            email = $"ncc@{prefix.ToLowerInvariant()}.vn",
            paymentTermsDays = 30
        });
        supResp.EnsureSuccessStatusCode();
        var sup = (await supResp.Content.ReadFromJsonAsync<SupplierDto>(JsonWebOptions))!;

        var contractResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/contracts", new
        {
            contractNo = $"HD-{prefix}-01",
            title = $"Hợp đồng {prefix}",
            counterpartyType = CounterpartyTypes.Customer,
            counterpartyName = cust.Name,
            counterpartyEmail = cust.Email,
            startDate = DateOnly.FromDateTime(DateTime.UtcNow.AddMonths(-6)).ToString("yyyy-MM-dd"),
            endDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(20)).ToString("yyyy-MM-dd"),
            contractValue = 500_000_000m
        });
        contractResp.EnsureSuccessStatusCode();
        var contract = (await contractResp.Content.ReadFromJsonAsync<ContractDto>(JsonWebOptions))!;

        var orderResp = await salesClient.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            orderNo = $"SO-{prefix}-01",
            customerId = cust.Id,
            warehouseId = wh.Id,
            orderDate = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd"),
            items = new[] { new { productId = prod.Id, qty = orderQty, unitPrice = salePrice } }
        });
        orderResp.EnsureSuccessStatusCode();
        var order = (await orderResp.Content.ReadFromJsonAsync<OrderSalesRepDto>(JsonWebOptions))!;

        var confirmResp = await salesClient.PostAsync($"/api/v1/erp/orders/{order.Id}/confirm", null);
        confirmResp.EnsureSuccessStatusCode();

        var ownerOrder = (await ownerClient.GetFromJsonAsync<OrderFinancialDto>($"/api/v1/erp/orders/{order.Id}", JsonWebOptions))!;
        Assert.NotNull(ownerOrder.InvoiceId);

        return new SeededErpBundle(
            wh.Id, wh.Code,
            prod.Id, prod.Sku,
            cust.Id, cust.Code,
            sup.Id,
            order.Id, order.OrderNo,
            ownerOrder.InvoiceId!.Value,
            contract.Id);
    }

    private static async Task<DocumentDto> UploadAndIndexDocxAsync(
        SecurityRegressionFactory app,
        Guid tenantId,
        HttpClient client,
        string fileName,
        byte[] docxBytes,
        string title,
        string docType,
        string accessLevel)
    {
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(docxBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(DocumentUploadLimits.DocxMimeType);
        form.Add(fileContent, "file", fileName);
        form.Add(new StringContent(title), "title");
        form.Add(new StringContent(docType), "docType");
        form.Add(new StringContent(accessLevel), "accessLevel");
        form.Add(new StringContent("false"), "forceVisionOcr");

        var resp = await client.PostAsync("/api/v1/documents", form);
        resp.EnsureSuccessStatusCode();
        var doc = (await resp.Content.ReadFromJsonAsync<DocumentDto>(JsonWebOptions))!;

        using var scope = app.Services.CreateScope();
        var job = scope.ServiceProvider.GetRequiredService<IndexDocumentJob>();
        await job.ExecuteAsync(tenantId, doc.Id, CancellationToken.None);
        return doc;
    }

    private static byte[] BuildDocxBytes(string heading, string body)
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, true))
        {
            var mainPart = doc.AddMainDocumentPart();
            mainPart.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(new Body());
            var docBody = mainPart.Document.Body!;
            docBody.AppendChild(new Paragraph(
                new ParagraphProperties(new ParagraphStyleId { Val = "Heading1" }),
                new Run(new Text(heading))));
            foreach (var line in body.Split('\n'))
            {
                docBody.AppendChild(new Paragraph(new Run(new Text(line))));
            }
            mainPart.Document.Save();
        }
        return ms.ToArray();
    }

    private static async Task<Guid> SeedAnomalyAsync(
        SecurityRegressionFactory app,
        Guid tenantId,
        string ruleCode,
        string title,
        string visibleRoles)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AnomalyAutomationDbContext>();
        var now = DateTimeOffset.UtcNow;
        var anomaly = new Anomaly
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            RuleCode = ruleCode,
            DedupKey = $"{ruleCode}:{Guid.NewGuid():N}",
            Severity = AnomalySeverity.Warning,
            Title = title,
            Description = $"Chi tiết {title}",
            Status = AnomalyStatuses.Open,
            DetectedAt = now,
            VisibleRoles = visibleRoles,
            MetadataJson = "{}",
            CreatedAt = now,
            UpdatedAt = now
        };
        await db.ExecuteInTenantTransactionAsync(tenantId, async ct =>
        {
            db.Anomalies.Add(anomaly);
            await db.SaveChangesAsync(ct);
            return true;
        });
        return anomaly.Id;
    }

    private static async Task<Guid> CreateProposalViaServiceAsync(
        SecurityRegressionFactory app,
        Guid tenantId,
        string actionType,
        string title,
        string summary,
        string payloadJson)
    {
        using var scope = app.Services.CreateScope();
        var queue = scope.ServiceProvider.GetRequiredService<IApprovalQueueService>();
        var result = await queue.CreateProposalAsync(new CreateProposalRequest(
            tenantId,
            actionType,
            title,
            summary,
            payloadJson,
            Source: "AiAgent"));
        Assert.True(result.IsSuccess, result.ErrorMessage);
        return result.Value;
    }

    private sealed record SseFrame(string Event, string Data);

    private static async Task<List<SseFrame>> SendStreamAndParseSseAsync(
        HttpClient client,
        string url,
        object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(body)
        };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();

        var raw = await response.Content.ReadAsStringAsync();
        var frames = new List<SseFrame>();
        var blocks = raw.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries);

        foreach (var block in blocks)
        {
            string? eventName = null;
            var dataBuilder = new StringBuilder();
            foreach (var line in block.Split('\n'))
            {
                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    eventName = line["event:".Length..].Trim();
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (dataBuilder.Length > 0)
                    {
                        dataBuilder.Append('\n');
                    }
                    dataBuilder.Append(line["data:".Length..].TrimStart());
                }
            }

            if (!string.IsNullOrWhiteSpace(eventName))
            {
                frames.Add(new SseFrame(eventName, dataBuilder.ToString()));
            }
        }

        return frames;
    }

    private sealed record TenantRoleBundle(
        Guid TenantId,
        Guid OwnerUserId,
        string OwnerToken,
        Guid AccountantUserId,
        string AccountantToken,
        Guid WarehouseUserId,
        string WarehouseToken,
        Guid Sales1UserId,
        string Sales1Token,
        Guid Sales2UserId,
        string Sales2Token);

    private sealed class SecurityRegressionFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"sme_sec_reg_{Guid.NewGuid():N}.db");
        private readonly string _storagePath = Path.Combine(Path.GetTempPath(), $"sme_sec_files_{Guid.NewGuid():N}");
        private readonly string _connectionString;
        private readonly Action<IServiceCollection>? _configureTestServices;
        private string? _adminToken;

        public SecurityRegressionFactory(Action<IServiceCollection>? configureTestServices = null)
        {
            _connectionString = $"Data Source={_dbPath};Default Timeout=5";
            _configureTestServices = configureTestServices;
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

            var ragDb = scope.ServiceProvider.GetRequiredService<DocumentRagDbContext>();
            await ragDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();

            var aiDb = scope.ServiceProvider.GetRequiredService<AiAgentDbContext>();
            await aiDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();

            var anomalyDb = scope.ServiceProvider.GetRequiredService<AnomalyAutomationDbContext>();
            await anomalyDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
        }

        public HttpClient CreateAuthorizedClient(string accessToken)
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            return client;
        }

        public HttpClient CreateApiKeyClient(string plaintextKey)
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Add("X-Api-Key", plaintextKey);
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
                monthlyTokenQuota = 2_000_000L,
                ownerEmail = $"owner@{slug}.vn",
                warehousePrMaxQtyLimit = 50
            });
            provisionResp.EnsureSuccessStatusCode();
            var provisioned = (await provisionResp.Content.ReadFromJsonAsync<ProvisionTenantResponse>(JsonWebOptions))!;

            using var anonClient = CreateClient();
            var ownerAuth = await AcceptInvitationAsync(anonClient, provisioned.OwnerInvitation.InviteToken, "Owner User");
            using var ownerClient = CreateAuthorizedClient(ownerAuth.AccessToken);

            var accAuth = await InviteAndAcceptAsync(ownerClient, anonClient, $"acc@{slug}.vn", WorkspaceRoles.Accountant, "Accountant User");
            var whAuth = await InviteAndAcceptAsync(ownerClient, anonClient, $"wh@{slug}.vn", WorkspaceRoles.WarehouseManager, "Warehouse User");
            var sales1Auth = await InviteAndAcceptAsync(ownerClient, anonClient, $"sales1@{slug}.vn", WorkspaceRoles.SalesStaff, "Sales One");
            var sales2Auth = await InviteAndAcceptAsync(ownerClient, anonClient, $"sales2@{slug}.vn", WorkspaceRoles.SalesStaff, "Sales Two");

            return new TenantRoleBundle(
                provisioned.Tenant.Id,
                ownerAuth.User.Id, ownerAuth.AccessToken,
                accAuth.User.Id, accAuth.AccessToken,
                whAuth.User.Id, whAuth.AccessToken,
                sales1Auth.User.Id, sales1Auth.AccessToken,
                sales2Auth.User.Id, sales2Auth.AccessToken);
        }

        private async Task<string> EnsureAdminTokenAsync()
        {
            const string adminEmail = "sec-regression-admin@sme.local";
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

        private static async Task<AuthResponse> InviteAndAcceptAsync(
            HttpClient ownerClient,
            HttpClient anonClient,
            string email,
            string role,
            string fullName)
        {
            var inviteResp = await ownerClient.PostAsJsonAsync("/api/v1/workspace/invitations", new { email, role });
            inviteResp.EnsureSuccessStatusCode();
            var invite = (await inviteResp.Content.ReadFromJsonAsync<InviteMemberResponse>(JsonWebOptions))!;
            return await AcceptInvitationAsync(anonClient, invite.InviteToken, fullName);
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
                    ["DocumentStorage:Provider"] = "Local",
                    ["DocumentStorage:RootPath"] = _storagePath,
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
                services.AddSingleton<IBackgroundJobClient>(new NoOpBackgroundJobClient());
                _configureTestServices?.Invoke(services);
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

    private sealed class NoOpBackgroundJobClient : IBackgroundJobClient
    {
        public string Create(Job job, IState state) => Guid.NewGuid().ToString("N");
        public bool ChangeState(string jobId, IState state, string expectedState) => true;
    }
}

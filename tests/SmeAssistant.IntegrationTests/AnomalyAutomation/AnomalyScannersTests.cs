using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmeAssistant.Modules.AiAgent.Orchestration;
using SmeAssistant.Modules.AnomalyAutomation.Abstractions;
using SmeAssistant.Modules.AnomalyAutomation.Contracts;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.Modules.AnomalyAutomation.Hubs;
using SmeAssistant.Modules.AnomalyAutomation.Jobs;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.AnomalyAutomation.Services;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.Modules.IdentityTenancy.Domain;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.IntegrationTests.AnomalyAutomation;

public sealed class AnomalyScannersTests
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

        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    [Fact]
    public async Task RevenueDropScanner_TriggersOn30PercentDropWith14DayBaseline_AndDeduplicates()
    {
        await using var app = new ScannerTestFactory();
        await app.InitializeAsync();

        // Set clock to 2026-12-02T10:00:00+07:00 (03:00Z) so localToday = 2026-12-02, yesterday = 2026-12-01
        app.Clock.SetUtcNow(new DateTimeOffset(2026, 12, 2, 3, 0, 0, TimeSpan.Zero));

        var tenant = await app.BootstrapTenantWithAllRolesAsync("Revenue Co", "revenue-co");
        var localToday = new DateOnly(2026, 12, 2);
        var yesterday = localToday.AddDays(-1); // 2026-12-01

        // Seed 16 baseline days (2026-11-15 .. 2026-11-30) with ~1,000,000 VND/day, and yesterday with 200,000 VND (80% drop)
        await SeedSalesOrdersAsync(app, tenant.TenantId, localToday, baselineDays: 16, baselineDailyRevenue: 1_000_000m, yesterdayRevenue: 200_000m);

        var llmCallsBefore = app.LlmClient.CallCount;
        var firstRun = await RunScanAsync(app, tenant.TenantId);
        Assert.Equal(1, firstRun.AnomaliesCreated);
        Assert.Equal(1, firstRun.ProposalsDrafted);
        Assert.Equal(llmCallsBefore, app.LlmClient.CallCount); // ZERO LLM calls!

        // Second run on same day must deduplicate!
        var secondRun = await RunScanAsync(app, tenant.TenantId);
        Assert.Equal(0, secondRun.AnomaliesCreated);
        Assert.True(secondRun.SkippedDuplicates >= 1);

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        var anomalies = (await ownerClient.GetFromJsonAsync<List<AnomalyDto>>("/api/v1/anomalies", JsonWebOptions))!;
        var revAnomaly = Assert.Single(anomalies, a => a.RuleCode == AnomalyRuleCodes.RevenueDrop);
        Assert.Equal($"REVENUE_DROP:{yesterday:yyyy-MM-dd}", revAnomaly.DedupKey);
        Assert.Equal(AnomalyStatuses.Open, revAnomaly.Status);
        Assert.NotNull(revAnomaly.SuggestedProposalId);

        var proposal = (await ownerClient.GetFromJsonAsync<ApprovalProposalDto>(
            $"/api/v1/approvals/{revAnomaly.SuggestedProposalId}", JsonWebOptions))!;
        Assert.Equal(ActionTypes.GenerateAndSendReport, proposal.ActionType);
        Assert.Equal(ActionProposalStatuses.PendingApproval, proposal.Status);

        // Verify SignalR group push to Owner & Accountant
        Assert.Contains(app.HubClients.SentMessages, m =>
            m.GroupName == $"tenant:{tenant.TenantId:D}:role:{WorkspaceRoles.Owner}" &&
            m.Method == "AlertNotification");
        Assert.Contains(app.HubClients.SentMessages, m =>
            m.GroupName == $"tenant:{tenant.TenantId:D}:role:{WorkspaceRoles.Accountant}" &&
            m.Method == "AlertNotification");
    }

    [Fact]
    public async Task LowStockScanner_TriggersOnReorderOrBurnRate_AndDraftsPurchaseRequestProposal()
    {
        await using var app = new ScannerTestFactory();
        await app.InitializeAsync();
        app.Clock.SetUtcNow(new DateTimeOffset(2026, 12, 2, 3, 0, 0, TimeSpan.Zero));

        var tenant = await app.BootstrapTenantWithAllRolesAsync("LowStock Co", "lowstock-co");
        var localToday = new DateOnly(2026, 12, 2);

        Guid lowProdId;
        Guid burnProdId;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var tenantCtx = scope.ServiceProvider.GetRequiredService<MutableTenantContext>();
            tenantCtx.SetContext(tenant.TenantId, tenant.OwnerUserId, WorkspaceRoles.Owner);
            var erpDb = scope.ServiceProvider.GetRequiredService<ErpDbContext>();

            var warehouse = await erpDb.Warehouses.FirstAsync();
            var customer = new Customer { TenantId = tenant.TenantId, Code = "C-LS", Name = "Khach Hang LS" };
            var supplier = new Supplier { TenantId = tenant.TenantId, Code = "SUP-LS", Name = "NCC LS" };

            // Product 1: qty_on_hand (8) <= reorder_point (10)
            var p1 = new Product
            {
                TenantId = tenant.TenantId,
                Sku = "SKU-LOW-1",
                Name = "Sản phẩm tồn thấp",
                Unit = "Cái",
                CostPrice = 50_000m,
                SalePrice = 90_000m,
                ReorderPoint = 10m,
                LeadTimeDays = 5
            };

            // Product 2: qty_on_hand (20) > reorder_point (5), BUT 14d sales = 70 (avg 5/day), coverage = 4 days < lead_time (7 days)!
            var p2 = new Product
            {
                TenantId = tenant.TenantId,
                Sku = "SKU-BURN-2",
                Name = "Sản phẩm bán nhanh",
                Unit = "Cái",
                CostPrice = 40_000m,
                SalePrice = 80_000m,
                ReorderPoint = 5m,
                LeadTimeDays = 7
            };

            // Product 3: healthy stock (qty=100, reorder=10, 14d sales=14 -> avg 1/day, coverage 100d > 5d)
            var p3 = new Product
            {
                TenantId = tenant.TenantId,
                Sku = "SKU-OK-3",
                Name = "Sản phẩm ổn định",
                Unit = "Cái",
                CostPrice = 20_000m,
                SalePrice = 40_000m,
                ReorderPoint = 10m,
                LeadTimeDays = 5
            };

            erpDb.Customers.Add(customer);
            erpDb.Suppliers.Add(supplier);
            erpDb.Products.AddRange(p1, p2, p3);
            erpDb.InventoryBalances.AddRange(
                new InventoryBalance { TenantId = tenant.TenantId, WarehouseId = warehouse.Id, ProductId = p1.Id, QtyOnHand = 8m, QtyReserved = 0m },
                new InventoryBalance { TenantId = tenant.TenantId, WarehouseId = warehouse.Id, ProductId = p2.Id, QtyOnHand = 20m, QtyReserved = 0m },
                new InventoryBalance { TenantId = tenant.TenantId, WarehouseId = warehouse.Id, ProductId = p3.Id, QtyOnHand = 100m, QtyReserved = 0m });

            // Recent sales so p1 & p2 & p3 are not dead stock (and p2 has burn rate 5/day = 70 over 14 days)
            var order = new SalesOrder
            {
                TenantId = tenant.TenantId,
                OrderNo = "SO-LS-1",
                CustomerId = customer.Id,
                WarehouseId = warehouse.Id,
                OrderDate = localToday.AddDays(-2),
                Status = SalesOrderStatuses.Completed,
                TotalAmount = 6_240_000m,
                TotalCost = 3_130_000m
            };
            order.Items.AddRange(
            [
                new SalesOrderItem { TenantId = tenant.TenantId, SalesOrderId = order.Id, ProductId = p1.Id, Qty = 1m, UnitPrice = 90_000m, UnitCost = 50_000m, LineTotal = 90_000m },
                new SalesOrderItem { TenantId = tenant.TenantId, SalesOrderId = order.Id, ProductId = p2.Id, Qty = 70m, UnitPrice = 80_000m, UnitCost = 40_000m, LineTotal = 5_600_000m },
                new SalesOrderItem { TenantId = tenant.TenantId, SalesOrderId = order.Id, ProductId = p3.Id, Qty = 14m, UnitPrice = 40_000m, UnitCost = 20_000m, LineTotal = 560_000m }
            ]);
            erpDb.SalesOrders.Add(order);
            await erpDb.SaveChangesAsync();

            lowProdId = p1.Id;
            burnProdId = p2.Id;
        }

        var result = await RunScanAsync(app, tenant.TenantId);
        Assert.Equal(2, result.AnomaliesCreated);
        Assert.Equal(2, result.ProposalsDrafted);
        Assert.Equal(0, app.LlmClient.CallCount);

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        var anomalies = (await ownerClient.GetFromJsonAsync<List<AnomalyDto>>("/api/v1/anomalies", JsonWebOptions))!;
        Assert.Equal(2, anomalies.Count(a => a.RuleCode == AnomalyRuleCodes.LowStock));
        Assert.Contains(anomalies, a => a.EntityId == lowProdId);
        Assert.Contains(anomalies, a => a.EntityId == burnProdId);

        // Verify PR proposals drafted with 30-day target supply
        var burnAnomaly = anomalies.Single(a => a.EntityId == burnProdId);
        var burnProposal = (await ownerClient.GetFromJsonAsync<ApprovalProposalDto>(
            $"/api/v1/approvals/{burnAnomaly.SuggestedProposalId}", JsonWebOptions))!;
        Assert.Equal(ActionTypes.CreatePurchaseRequest, burnProposal.ActionType);
        using var payloadDoc = JsonDocument.Parse(burnProposal.PayloadJson);
        var firstItem = payloadDoc.RootElement.GetProperty("items")[0];
        // ceil(5 * 30 - 20) = 130
        Assert.Equal(130m, firstItem.GetProperty("qtyRequested").GetDecimal());
    }

    [Fact]
    public async Task DeadStockScanner_FlagsStockWithNoSalesIn60Days()
    {
        await using var app = new ScannerTestFactory();
        await app.InitializeAsync();
        app.Clock.SetUtcNow(new DateTimeOffset(2026, 12, 2, 3, 0, 0, TimeSpan.Zero));

        var tenant = await app.BootstrapTenantWithAllRolesAsync("DeadStock Co", "deadstock-co");
        var localToday = new DateOnly(2026, 12, 2);

        Guid deadProdId;
        Guid activeProdId;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var tenantCtx = scope.ServiceProvider.GetRequiredService<MutableTenantContext>();
            tenantCtx.SetContext(tenant.TenantId, tenant.OwnerUserId, WorkspaceRoles.Owner);
            var erpDb = scope.ServiceProvider.GetRequiredService<ErpDbContext>();

            var warehouse = await erpDb.Warehouses.FirstAsync();
            var customer = new Customer { TenantId = tenant.TenantId, Code = "C-DS", Name = "Khach Hang DS" };

            var deadProduct = new Product
            {
                TenantId = tenant.TenantId,
                Sku = "SKU-DEAD-60",
                Name = "Hàng tồn chậm",
                Unit = "Hộp",
                CostPrice = 100_000m,
                SalePrice = 150_000m,
                ReorderPoint = 0m,
                LeadTimeDays = 5
            };
            var activeProduct = new Product
            {
                TenantId = tenant.TenantId,
                Sku = "SKU-ACTIVE-10",
                Name = "Hàng bán đều",
                Unit = "Hộp",
                CostPrice = 100_000m,
                SalePrice = 150_000m,
                ReorderPoint = 0m,
                LeadTimeDays = 5
            };

            erpDb.Customers.Add(customer);
            erpDb.Products.AddRange(deadProduct, activeProduct);
            erpDb.InventoryBalances.AddRange(
                new InventoryBalance { TenantId = tenant.TenantId, WarehouseId = warehouse.Id, ProductId = deadProduct.Id, QtyOnHand = 50m },
                new InventoryBalance { TenantId = tenant.TenantId, WarehouseId = warehouse.Id, ProductId = activeProduct.Id, QtyOnHand = 50m });

            // Old order 75 days ago for deadProduct, recent order 10 days ago for activeProduct
            var oldOrder = new SalesOrder
            {
                TenantId = tenant.TenantId,
                OrderNo = "SO-OLD-75",
                CustomerId = customer.Id,
                WarehouseId = warehouse.Id,
                OrderDate = localToday.AddDays(-75),
                Status = SalesOrderStatuses.Completed,
                TotalAmount = 150_000m,
                TotalCost = 100_000m
            };
            oldOrder.Items.Add(new SalesOrderItem
            {
                TenantId = tenant.TenantId,
                SalesOrderId = oldOrder.Id,
                ProductId = deadProduct.Id,
                Qty = 1m,
                UnitPrice = 150_000m,
                UnitCost = 100_000m,
                LineTotal = 150_000m
            });

            var recentOrder = new SalesOrder
            {
                TenantId = tenant.TenantId,
                OrderNo = "SO-NEW-10",
                CustomerId = customer.Id,
                WarehouseId = warehouse.Id,
                OrderDate = localToday.AddDays(-10),
                Status = SalesOrderStatuses.Confirmed,
                TotalAmount = 150_000m,
                TotalCost = 100_000m
            };
            recentOrder.Items.Add(new SalesOrderItem
            {
                TenantId = tenant.TenantId,
                SalesOrderId = recentOrder.Id,
                ProductId = activeProduct.Id,
                Qty = 1m,
                UnitPrice = 150_000m,
                UnitCost = 100_000m,
                LineTotal = 150_000m
            });

            erpDb.SalesOrders.AddRange(oldOrder, recentOrder);
            await erpDb.SaveChangesAsync();

            deadProdId = deadProduct.Id;
            activeProdId = activeProduct.Id;
        }

        var result = await RunScanAsync(app, tenant.TenantId);
        Assert.Equal(1, result.AnomaliesCreated);
        Assert.Equal(0, app.LlmClient.CallCount);

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        var anomalies = (await ownerClient.GetFromJsonAsync<List<AnomalyDto>>("/api/v1/anomalies", JsonWebOptions))!;
        var deadAnomaly = Assert.Single(anomalies, a => a.RuleCode == AnomalyRuleCodes.DeadStock);
        Assert.Equal(deadProdId, deadAnomaly.EntityId);
        Assert.DoesNotContain(anomalies, a => a.EntityId == activeProdId);
        Assert.Equal($"DEAD_STOCK:{deadProdId:D}:{localToday:yyyy-MM}", deadAnomaly.DedupKey);

        var proposal = (await ownerClient.GetFromJsonAsync<ApprovalProposalDto>(
            $"/api/v1/approvals/{deadAnomaly.SuggestedProposalId}", JsonWebOptions))!;
        Assert.Equal(ActionTypes.GenerateAndSendReport, proposal.ActionType);
        Assert.Equal(WorkspaceRoles.Owner, proposal.RequiredApproverRole);

        // Owner sees stockValue in MetadataJson, while WarehouseManager MUST NOT see any cost/valuation fields
        Assert.Contains("stockValue", deadAnomaly.MetadataJson, StringComparison.OrdinalIgnoreCase);

        using var whClient = app.CreateAuthorizedClient(tenant.WarehouseToken);
        var whAnomalies = (await whClient.GetFromJsonAsync<List<AnomalyDto>>("/api/v1/anomalies", JsonWebOptions))!;
        var whDeadAnomaly = Assert.Single(whAnomalies, a => a.RuleCode == AnomalyRuleCodes.DeadStock);
        Assert.DoesNotContain("stockValue", whDeadAnomaly.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("costPrice", whDeadAnomaly.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unitCost", whDeadAnomaly.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("estimatedAmount", whDeadAnomaly.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("totalCost", whDeadAnomaly.MetadataJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExpiringContractAndOverdueInvoiceScanners_DraftTypedReminderProposalsWithoutLlm()
    {
        await using var app = new ScannerTestFactory();
        await app.InitializeAsync();
        app.Clock.SetUtcNow(new DateTimeOffset(2026, 12, 2, 3, 0, 0, TimeSpan.Zero));

        var tenant = await app.BootstrapTenantWithAllRolesAsync("ContractInvoice Co", "contract-invoice-co");
        var localToday = new DateOnly(2026, 12, 2);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var tenantCtx = scope.ServiceProvider.GetRequiredService<MutableTenantContext>();
            tenantCtx.SetContext(tenant.TenantId, tenant.OwnerUserId, WorkspaceRoles.Owner);
            var erpDb = scope.ServiceProvider.GetRequiredService<ErpDbContext>();

            var customer = new Customer
            {
                TenantId = tenant.TenantId,
                Code = "C-INV",
                Name = "Công ty Khách Hàng ABC",
                Email = "ketoan@abc.vn"
            };
            erpDb.Customers.Add(customer);

            // Contract expiring in 5 days -> bucket 7d, Critical
            var contract = new Contract
            {
                TenantId = tenant.TenantId,
                ContractNo = "HD-2026-009",
                Title = "Hợp đồng cung cấp dịch vụ 2026",
                CounterpartyType = CounterpartyTypes.Customer,
                CounterpartyName = "Đối tác XYZ",
                CounterpartyEmail = "partner@xyz.vn",
                StartDate = localToday.AddMonths(-11),
                EndDate = localToday.AddDays(5),
                ContractValue = 120_000_000m,
                Status = ContractStatuses.Active
            };
            erpDb.Contracts.Add(contract);

            // Overdue invoice due 10 days ago
            var invoice = new Invoice
            {
                TenantId = tenant.TenantId,
                InvoiceNo = "INV-2026-888",
                CustomerId = customer.Id,
                IssueDate = localToday.AddDays(-40),
                DueDate = localToday.AddDays(-10),
                TotalAmount = 50_000_000m,
                PaidAmount = 20_000_000m,
                Status = InvoiceStatuses.PartiallyPaid
            };
            erpDb.Invoices.Add(invoice);
            await erpDb.SaveChangesAsync();
        }

        var result = await RunScanAsync(app, tenant.TenantId);
        Assert.Equal(2, result.AnomaliesCreated);
        Assert.Equal(2, result.ProposalsDrafted);
        Assert.Equal(0, app.LlmClient.CallCount); // Pure deterministic Vietnamese templates

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        var anomalies = (await ownerClient.GetFromJsonAsync<List<AnomalyDto>>("/api/v1/anomalies", JsonWebOptions))!;

        var contractAnomaly = Assert.Single(anomalies, a => a.RuleCode == AnomalyRuleCodes.ContractExpiring);
        Assert.Equal(AnomalySeverity.Critical, contractAnomaly.Severity);
        Assert.EndsWith(":7d", contractAnomaly.DedupKey);

        var contractProposal = (await ownerClient.GetFromJsonAsync<ApprovalProposalDto>(
            $"/api/v1/approvals/{contractAnomaly.SuggestedProposalId}", JsonWebOptions))!;
        Assert.Equal(ActionTypes.SendContractRenewalEmail, contractProposal.ActionType);
        using (var contractDoc = JsonDocument.Parse(contractProposal.PayloadJson))
        {
            Assert.Equal("HD-2026-009", contractDoc.RootElement.GetProperty("contractNo").GetString());
            Assert.Equal("Đối tác XYZ", contractDoc.RootElement.GetProperty("counterpartyName").GetString());
            Assert.Contains("HD-2026-009", contractDoc.RootElement.GetProperty("body").GetString());
        }

        var invoiceAnomaly = Assert.Single(anomalies, a => a.RuleCode == AnomalyRuleCodes.InvoiceOverdue);
        var debtProposal = (await ownerClient.GetFromJsonAsync<ApprovalProposalDto>(
            $"/api/v1/approvals/{invoiceAnomaly.SuggestedProposalId}", JsonWebOptions))!;
        Assert.Equal(ActionTypes.SendDebtReminderEmail, debtProposal.ActionType);
        using (var debtDoc = JsonDocument.Parse(debtProposal.PayloadJson))
        {
            Assert.Equal("INV-2026-888", debtDoc.RootElement.GetProperty("invoiceNo").GetString());
            Assert.Equal(30_000_000m, debtDoc.RootElement.GetProperty("remainingAmount").GetDecimal());
            Assert.Contains("30,000,000", debtDoc.RootElement.GetProperty("body").GetString()!.Replace(".", ","));
        }
    }

    [Fact]
    public async Task SnoozedAnomaly_IsSuppressedFor7Days()
    {
        await using var app = new ScannerTestFactory();
        await app.InitializeAsync();
        app.Clock.SetUtcNow(new DateTimeOffset(2026, 12, 2, 3, 0, 0, TimeSpan.Zero));

        var tenant = await app.BootstrapTenantWithAllRolesAsync("Snooze Co", "snooze-co");
        var localToday = new DateOnly(2026, 12, 2);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var tenantCtx = scope.ServiceProvider.GetRequiredService<MutableTenantContext>();
            tenantCtx.SetContext(tenant.TenantId, tenant.OwnerUserId, WorkspaceRoles.Owner);
            var erpDb = scope.ServiceProvider.GetRequiredService<ErpDbContext>();

            var contract = new Contract
            {
                TenantId = tenant.TenantId,
                ContractNo = "HD-SNOOZE-01",
                Title = "Hợp đồng thử nghiệm Snooze",
                CounterpartyType = CounterpartyTypes.Partner,
                CounterpartyName = "Đối tác Snooze",
                CounterpartyEmail = "snooze@partner.vn",
                StartDate = localToday.AddMonths(-6),
                EndDate = localToday.AddDays(28), // 30d bucket (stays 30d even after +8d so same dedupKey re-triggers!)
                ContractValue = 50_000_000m,
                Status = ContractStatuses.Active
            };
            erpDb.Contracts.Add(contract);
            await erpDb.SaveChangesAsync();
        }

        var initialRun = await RunScanAsync(app, tenant.TenantId);
        Assert.Equal(1, initialRun.AnomaliesCreated);

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        var anomalies = (await ownerClient.GetFromJsonAsync<List<AnomalyDto>>("/api/v1/anomalies", JsonWebOptions))!;
        var target = Assert.Single(anomalies);

        // Snooze for 7 days
        var snoozeResp = await ownerClient.PostAsJsonAsync($"/api/v1/anomalies/{target.Id}/snooze", new { days = 7 });
        Assert.Equal(HttpStatusCode.OK, snoozeResp.StatusCode);
        var snoozed = (await snoozeResp.Content.ReadFromJsonAsync<AnomalyDto>(JsonWebOptions))!;
        Assert.Equal(AnomalyStatuses.Snoozed, snoozed.Status);
        Assert.NotNull(snoozed.SnoozedUntil);

        // Advance 3 days -> still within 7-day snooze window -> scanner skips
        app.Clock.Advance(TimeSpan.FromDays(3));
        var suppressedRun = await RunScanAsync(app, tenant.TenantId);
        Assert.Equal(0, suppressedRun.AnomaliesCreated);

        // Advance another 5 days (total 8 days) -> snooze expired -> same bucket (endDate now in 4d -> or adjust to 20d contract so bucket stays same; wait: 12-8=4d is 7d bucket; let's check both!)
        // Wait: 12 - 8 = 4 days -> 7d bucket, so even with same dedup key let's ensure snooze expiration works when dedupKey matches:
        // Advance 5 days (total 8 days) and check that 7d bucket triggers OR test with a DeadStock/LowStock/Contract!
        app.Clock.Advance(TimeSpan.FromDays(5));
        var afterExpiryRun = await RunScanAsync(app, tenant.TenantId);
        Assert.Equal(1, afterExpiryRun.AnomaliesCreated);
    }

    [Fact]
    public async Task AnomalyQueryService_FiltersByCallerRole_AndRlsPoliciesCoverNewTables()
    {
        await using var app = new ScannerTestFactory();
        await app.InitializeAsync();
        app.Clock.SetUtcNow(new DateTimeOffset(2026, 12, 2, 3, 0, 0, TimeSpan.Zero));

        var tenant = await app.BootstrapTenantWithAllRolesAsync("RoleFilter Co", "rolefilter-co");
        var localToday = new DateOnly(2026, 12, 2);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var tenantCtx = scope.ServiceProvider.GetRequiredService<MutableTenantContext>();
            tenantCtx.SetContext(tenant.TenantId, tenant.OwnerUserId, WorkspaceRoles.Owner);
            var erpDb = scope.ServiceProvider.GetRequiredService<ErpDbContext>();

            var warehouse = await erpDb.Warehouses.FirstAsync();
            var lowProd = new Product
            {
                TenantId = tenant.TenantId,
                Sku = "SKU-WH-1",
                Name = "Sản phẩm kho",
                Unit = "Cái",
                CostPrice = 10_000m,
                SalePrice = 20_000m,
                ReorderPoint = 20m,
                LeadTimeDays = 5
            };
            erpDb.Products.Add(lowProd);
            erpDb.InventoryBalances.Add(new InventoryBalance
            {
                TenantId = tenant.TenantId,
                WarehouseId = warehouse.Id,
                ProductId = lowProd.Id,
                QtyOnHand = 5m
            });

            var customer = new Customer { TenantId = tenant.TenantId, Code = "C-RF", Name = "KH RoleFilter", Email = "rf@kh.vn" };
            erpDb.Customers.Add(customer);
            var recentSale = new SalesOrder
            {
                TenantId = tenant.TenantId,
                OrderNo = "SO-RF-1",
                CustomerId = customer.Id,
                WarehouseId = warehouse.Id,
                OrderDate = localToday.AddDays(-3),
                Status = SalesOrderStatuses.Completed,
                TotalAmount = 20_000m,
                TotalCost = 10_000m
            };
            recentSale.Items.Add(new SalesOrderItem
            {
                TenantId = tenant.TenantId,
                SalesOrderId = recentSale.Id,
                ProductId = lowProd.Id,
                Qty = 1m,
                UnitPrice = 20_000m,
                UnitCost = 10_000m,
                LineTotal = 20_000m
            });
            erpDb.SalesOrders.Add(recentSale);
            erpDb.Invoices.Add(new Invoice
            {
                TenantId = tenant.TenantId,
                InvoiceNo = "INV-RF-1",
                CustomerId = customer.Id,
                IssueDate = localToday.AddDays(-20),
                DueDate = localToday.AddDays(-5),
                TotalAmount = 10_000_000m,
                PaidAmount = 0m,
                Status = InvoiceStatuses.Unpaid
            });

            await erpDb.SaveChangesAsync();
        }

        await RunScanAsync(app, tenant.TenantId);

        // Verify IAnomalyQueryService filters by caller role
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var querySvc = scope.ServiceProvider.GetRequiredService<IAnomalyQueryService>();
            var ownerList = await querySvc.GetActiveAnomaliesAsync(tenant.TenantId, WorkspaceRoles.Owner);
            var accList = await querySvc.GetActiveAnomaliesAsync(tenant.TenantId, WorkspaceRoles.Accountant);
            var whList = await querySvc.GetActiveAnomaliesAsync(tenant.TenantId, WorkspaceRoles.WarehouseManager);
            var salesList = await querySvc.GetActiveAnomaliesAsync(tenant.TenantId, WorkspaceRoles.SalesStaff);

            Assert.Equal(2, ownerList.Count);
            Assert.Single(accList, a => a.RuleCode == AnomalyRuleCodes.InvoiceOverdue);
            Assert.Single(whList, a => a.RuleCode == AnomalyRuleCodes.LowStock);
            Assert.Empty(salesList);
        }

        // Verify AlertsHub enforces JWT auth & binds tenant:role group strictly from claims
        using var anonClient = app.CreateClient();
        var unauthNeg = await anonClient.PostAsync("/hubs/alerts/negotiate?negotiateVersion=1", null);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthNeg.StatusCode);

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        var authNeg = await ownerClient.PostAsync("/hubs/alerts/negotiate?negotiateVersion=1", null);
        Assert.Equal(HttpStatusCode.OK, authNeg.StatusCode);

        // Verify AlertsHub OnConnectedAsync binds exact group from JWT claims
        var groupSpy = new RecordingGroupManager();
        var hub = new AlertsHub();
        SetHubContext(hub, groupSpy, tenant.TenantId, WorkspaceRoles.Accountant, "conn-1");
        await hub.OnConnectedAsync();
        Assert.Contains(groupSpy.AddedGroups, g => g == ("conn-1", $"tenant:{tenant.TenantId:D}:role:{WorkspaceRoles.Accountant}"));

        // Verify polish-draft endpoint returns suggestion without auto-approving, and returns 429 QUOTA_EXHAUSTED when quota is 0
        using var accClient = app.CreateAuthorizedClient(tenant.AccountantToken);
        var accProposals = (await accClient.GetFromJsonAsync<List<ApprovalProposalDto>>("/api/v1/approvals", JsonWebOptions))!;
        var debtProposal = Assert.Single(accProposals, p => p.ActionType == ActionTypes.SendDebtReminderEmail);

        var polishResp = await accClient.PostAsJsonAsync($"/api/v1/approvals/{debtProposal.Id}/polish-draft", new { });
        Assert.Equal(HttpStatusCode.OK, polishResp.StatusCode);
        var polished = (await polishResp.Content.ReadFromJsonAsync<PolishDraftResponse>(JsonWebOptions))!;
        Assert.False(string.IsNullOrWhiteSpace(polished.Subject));
        Assert.False(string.IsNullOrWhiteSpace(polished.Body));

        // Proposal must remain PendingApproval (NOT auto-approved!)
        var unchangedProposal = (await accClient.GetFromJsonAsync<ApprovalProposalDto>($"/api/v1/approvals/{debtProposal.Id}", JsonWebOptions))!;
        Assert.Equal(ActionProposalStatuses.PendingApproval, unchangedProposal.Status);

        // Simulate quota exhaustion -> 429 QUOTA_EXHAUSTED
        app.QuotaService.ForceExhausted = true;
        var exhaustedResp = await accClient.PostAsJsonAsync($"/api/v1/approvals/{debtProposal.Id}/polish-draft", new { });
        Assert.Equal(HttpStatusCode.TooManyRequests, exhaustedResp.StatusCode);
        var exhaustedBody = await exhaustedResp.Content.ReadAsStringAsync();
        Assert.Contains("QUOTA_EXHAUSTED", exhaustedBody);

        // Verify role-aware /api/v1/dashboard/summary & Owner-only rules/run-now endpoints
        var ownerDash = (await ownerClient.GetFromJsonAsync<DashboardSummaryDto>("/api/v1/dashboard/summary", JsonWebOptions))!;
        Assert.Equal(2, ownerDash.OpenAnomaliesCount);
        Assert.NotNull(ownerDash.OverdueInvoicesCount);
        Assert.NotNull(ownerDash.LowStockCount);

        using var whClient = app.CreateAuthorizedClient(tenant.WarehouseToken);
        var whDash = (await whClient.GetFromJsonAsync<DashboardSummaryDto>("/api/v1/dashboard/summary", JsonWebOptions))!;
        Assert.Equal(1, whDash.OpenAnomaliesCount);
        Assert.Null(whDash.OverdueInvoicesCount);
        Assert.Null(whDash.Revenue30d);
        Assert.NotNull(whDash.LowStockCount);

        var whRuleResp = await whClient.PutAsJsonAsync("/api/v1/anomalies/rules/DEAD_STOCK", new { isEnabled = true, thresholdValue = 90m });
        Assert.Equal(HttpStatusCode.Forbidden, whRuleResp.StatusCode);

        var ownerRuleResp = await ownerClient.PutAsJsonAsync("/api/v1/anomalies/rules/DEAD_STOCK", new { isEnabled = true, thresholdValue = 90m });
        Assert.Equal(HttpStatusCode.OK, ownerRuleResp.StatusCode);
        var updatedRule = (await ownerRuleResp.Content.ReadFromJsonAsync<TenantAlertRuleDto>(JsonWebOptions))!;
        Assert.Equal(90m, updatedRule.ThresholdValue);

        var runNowResp = await ownerClient.PostAsync("/api/v1/anomalies/run-now", null);
        Assert.Equal(HttpStatusCode.OK, runNowResp.StatusCode);

        // Verify 02_rls_policies.sql covers anomalies and tenant_alert_rules
        var rlsPath = Path.Combine(GetRepoRoot(), "database", "scripts", "02_rls_policies.sql");
        var rlsSql = await File.ReadAllTextAsync(rlsPath);
        foreach (var table in new[] { "anomalies", "tenant_alert_rules" })
        {
            Assert.Matches(new Regex($@"ALTER\s+TABLE\s+{table}\s+ENABLE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), rlsSql);
            Assert.Matches(new Regex($@"ALTER\s+TABLE\s+{table}\s+FORCE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), rlsSql);
            Assert.Matches(new Regex($@"CREATE\s+POLICY\s+tenant_isolation_{table}\s+ON\s+{table}\b", RegexOptions.IgnoreCase), rlsSql);
            Assert.Contains(table, rlsSql, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task PolishDraft_EnforcesTypeStateRoleGuards_AndFallsBackGracefullyOnLlmException()
    {
        await using var app = new ScannerTestFactory();
        await app.InitializeAsync();
        app.Clock.SetUtcNow(new DateTimeOffset(2026, 12, 2, 3, 0, 0, TimeSpan.Zero));

        var tenant = await app.BootstrapTenantWithAllRolesAsync("Polish Guard Co", "polish-guard-co");
        var localToday = new DateOnly(2026, 12, 2);

        Guid prProposalId;
        Guid contractProposalId;
        Guid debtProposalId;

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var tenantCtx = scope.ServiceProvider.GetRequiredService<MutableTenantContext>();
            tenantCtx.SetContext(tenant.TenantId, tenant.OwnerUserId, WorkspaceRoles.Owner);
            var erpDb = scope.ServiceProvider.GetRequiredService<ErpDbContext>();

            var warehouse = await erpDb.Warehouses.FirstAsync();
            var product = new Product
            {
                TenantId = tenant.TenantId,
                Sku = "SKU-PG-1",
                Name = "Sản phẩm Guard",
                Unit = "Cái",
                CostPrice = 10_000m,
                SalePrice = 20_000m,
                ReorderPoint = 20m,
                LeadTimeDays = 5
            };
            erpDb.Products.Add(product);
            erpDb.InventoryBalances.Add(new InventoryBalance
            {
                TenantId = tenant.TenantId,
                WarehouseId = warehouse.Id,
                ProductId = product.Id,
                QtyOnHand = 5m
            });

            var customer = new Customer { TenantId = tenant.TenantId, Code = "C-PG", Name = "KH Guard", Email = "pg@kh.vn" };
            erpDb.Customers.Add(customer);
            erpDb.Invoices.Add(new Invoice
            {
                TenantId = tenant.TenantId,
                InvoiceNo = "INV-PG-1",
                CustomerId = customer.Id,
                IssueDate = localToday.AddDays(-20),
                DueDate = localToday.AddDays(-5),
                TotalAmount = 10_000_000m,
                PaidAmount = 0m,
                Status = InvoiceStatuses.Unpaid
            });

            erpDb.Contracts.Add(new Contract
            {
                TenantId = tenant.TenantId,
                ContractNo = "HD-PG-1",
                Title = "Hợp đồng Guard",
                CounterpartyType = CounterpartyTypes.Partner,
                CounterpartyName = "Đối tác Guard",
                CounterpartyEmail = "guard@partner.vn",
                StartDate = localToday.AddMonths(-6),
                EndDate = localToday.AddDays(5),
                ContractValue = 50_000_000m,
                Status = ContractStatuses.Active
            });

            await erpDb.SaveChangesAsync();
        }

        await RunScanAsync(app, tenant.TenantId);

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        using var accClient = app.CreateAuthorizedClient(tenant.AccountantToken);

        var proposals = (await ownerClient.GetFromJsonAsync<List<ApprovalProposalDto>>("/api/v1/approvals", JsonWebOptions))!;
        prProposalId = proposals.Single(p => p.ActionType == ActionTypes.CreatePurchaseRequest).Id;
        contractProposalId = proposals.Single(p => p.ActionType == ActionTypes.SendContractRenewalEmail).Id;
        debtProposalId = proposals.Single(p => p.ActionType == ActionTypes.SendDebtReminderEmail).Id;

        // 1. Type guard: CreatePurchaseRequest must be rejected with 400 INVALID_ACTION_TYPE
        var prPolishResp = await ownerClient.PostAsJsonAsync($"/api/v1/approvals/{prProposalId}/polish-draft", new { });
        Assert.Equal(HttpStatusCode.BadRequest, prPolishResp.StatusCode);
        Assert.Contains("INVALID_ACTION_TYPE", await prPolishResp.Content.ReadAsStringAsync());

        // 2. Role guard: Accountant cannot polish Owner-only SendContractRenewalEmail -> 403
        var accContractResp = await accClient.PostAsJsonAsync($"/api/v1/approvals/{contractProposalId}/polish-draft", new { });
        Assert.Equal(HttpStatusCode.Forbidden, accContractResp.StatusCode);

        // 3. LLM exception fallback: upstream LLM outage returns 200 OK with clean fallback (never 500)
        app.LlmClient.ThrowOnNextCall = true;
        var outageResp = await accClient.PostAsJsonAsync($"/api/v1/approvals/{debtProposalId}/polish-draft", new { });
        Assert.Equal(HttpStatusCode.OK, outageResp.StatusCode);
        var fallbackPolished = (await outageResp.Content.ReadFromJsonAsync<PolishDraftResponse>(JsonWebOptions))!;
        Assert.True(fallbackPolished.UsedFallback);
        Assert.False(string.IsNullOrWhiteSpace(fallbackPolished.Subject));
        Assert.False(string.IsNullOrWhiteSpace(fallbackPolished.Body));

        // 4. State guard: once rejected (non-PendingApproval), polish-draft returns 409 CONFLICT
        var rejectResp = await accClient.PostAsJsonAsync($"/api/v1/approvals/{debtProposalId}/reject", new { reason = "Không cần gửi" });
        Assert.Equal(HttpStatusCode.OK, rejectResp.StatusCode);

        var postRejectPolish = await accClient.PostAsJsonAsync($"/api/v1/approvals/{debtProposalId}/polish-draft", new { });
        Assert.Equal(HttpStatusCode.Conflict, postRejectPolish.StatusCode);
        Assert.Contains("PROPOSAL_ALREADY_PROCESSED", await postRejectPolish.Content.ReadAsStringAsync());
    }

    private static async Task<AnomalyScanRunResult> RunScanAsync(ScannerTestFactory app, Guid tenantId)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<IAnomalyScannerOrchestrator>();
        return await orchestrator.RunForTenantAsync(tenantId);
    }

    private static async Task SeedSalesOrdersAsync(
        ScannerTestFactory app,
        Guid tenantId,
        DateOnly localToday,
        int baselineDays,
        decimal baselineDailyRevenue,
        decimal yesterdayRevenue)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var tenantCtx = scope.ServiceProvider.GetRequiredService<MutableTenantContext>();
        tenantCtx.SetContext(tenantId, null, WorkspaceRoles.Owner);
        var erpDb = scope.ServiceProvider.GetRequiredService<ErpDbContext>();

        var warehouse = await erpDb.Warehouses.FirstAsync();
        var customer = new Customer { TenantId = tenantId, Code = "C-REV", Name = "KH Revenue" };
        var product = new Product
        {
            TenantId = tenantId,
            Sku = "SKU-REV-1",
            Name = "SP Revenue",
            Unit = "Cái",
            CostPrice = 50_000m,
            SalePrice = 100_000m,
            ReorderPoint = 0m,
            LeadTimeDays = 5
        };
        erpDb.Customers.Add(customer);
        erpDb.Products.Add(product);
        erpDb.InventoryBalances.Add(new InventoryBalance
        {
            TenantId = tenantId,
            WarehouseId = warehouse.Id,
            ProductId = product.Id,
            QtyOnHand = 500m
        });

        var yesterday = localToday.AddDays(-1);
        for (var i = 1; i <= baselineDays; i++)
        {
            var date = yesterday.AddDays(-i);
            var order = new SalesOrder
            {
                TenantId = tenantId,
                OrderNo = $"SO-BASE-{i:D2}",
                CustomerId = customer.Id,
                WarehouseId = warehouse.Id,
                OrderDate = date,
                Status = SalesOrderStatuses.Completed,
                TotalAmount = baselineDailyRevenue,
                TotalCost = baselineDailyRevenue * 0.5m
            };
            order.Items.Add(new SalesOrderItem
            {
                TenantId = tenantId,
                SalesOrderId = order.Id,
                ProductId = product.Id,
                Qty = 10m,
                UnitPrice = baselineDailyRevenue / 10m,
                UnitCost = (baselineDailyRevenue * 0.5m) / 10m,
                LineTotal = baselineDailyRevenue
            });
            erpDb.SalesOrders.Add(order);
        }

        var yesterdayOrder = new SalesOrder
        {
            TenantId = tenantId,
            OrderNo = "SO-YESTERDAY",
            CustomerId = customer.Id,
            WarehouseId = warehouse.Id,
            OrderDate = yesterday,
            Status = SalesOrderStatuses.Confirmed,
            TotalAmount = yesterdayRevenue,
            TotalCost = yesterdayRevenue * 0.5m
        };
        yesterdayOrder.Items.Add(new SalesOrderItem
        {
            TenantId = tenantId,
            SalesOrderId = yesterdayOrder.Id,
            ProductId = product.Id,
            Qty = 2m,
            UnitPrice = yesterdayRevenue / 2m,
            UnitCost = (yesterdayRevenue * 0.5m) / 2m,
            LineTotal = yesterdayRevenue
        });
        erpDb.SalesOrders.Add(yesterdayOrder);

        await erpDb.SaveChangesAsync();
    }

    private static void SetHubContext(
        AlertsHub hub,
        IGroupManager groups,
        Guid tenantId,
        string role,
        string connectionId)
    {
        var identity = new ClaimsIdentity(
        [
            new Claim("sub", Guid.NewGuid().ToString("D")),
            new Claim("tid", tenantId.ToString("D")),
            new Claim("role", role)
        ], "Bearer");

        var callerContext = new FakeHubCallerContext(connectionId, new ClaimsPrincipal(identity));
        typeof(Hub).GetProperty(nameof(Hub.Context))!.SetValue(hub, callerContext);
        typeof(Hub).GetProperty(nameof(Hub.Groups))!.SetValue(hub, groups);
    }

    private sealed class FakeHubCallerContext(string connectionId, ClaimsPrincipal user) : HubCallerContext
    {
        public override string ConnectionId => connectionId;
        public override string? UserIdentifier => user.FindFirst("sub")?.Value;
        public override ClaimsPrincipal? User => user;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override Microsoft.AspNetCore.Http.Features.IFeatureCollection Features { get; } =
            new Microsoft.AspNetCore.Http.Features.FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() { }
    }

    private sealed class RecordingGroupManager : IGroupManager
    {
        public List<(string ConnectionId, string GroupName)> AddedGroups { get; } = [];

        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            AddedGroups.Add((connectionId, groupName));
            return Task.CompletedTask;
        }

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed record TenantRoleBundle(
        Guid TenantId,
        Guid OwnerUserId,
        string OwnerToken,
        string AccountantToken,
        string WarehouseToken,
        string SalesToken);

    private sealed class TestTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow = new(2026, 12, 2, 3, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void SetUtcNow(DateTimeOffset utcNow) => _utcNow = utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class CountingLlmClient : IAgentLlmClient
    {
        public int CallCount { get; private set; }
        public bool ThrowOnNextCall { get; set; }

        public async IAsyncEnumerable<AgentLlmStreamChunk> StreamTurnAsync(
            IReadOnlyList<AgentLlmMessage> messages,
            Microsoft.SemanticKernel.Kernel kernel,
            bool allowToolCalls,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            CallCount++;
            if (ThrowOnNextCall)
            {
                ThrowOnNextCall = false;
                throw new HttpRequestException("Simulated upstream LLM outage.");
            }

            yield return new AgentLlmStreamChunk(
                TextDelta: "{\"subject\":\"[Công ty] Thư nhắc thanh toán lịch sự\",\"body\":\"Kính gửi Quý khách hàng, chúng tôi xin phép nhắc nhẹ hóa đơn quá hạn.\"}",
                PromptTokens: 40,
                CompletionTokens: 30,
                ModelName: "test-llm");
            await Task.CompletedTask;
        }
    }

    private sealed class ToggleQuotaService : IQuotaService
    {
        public bool ForceExhausted { get; set; }

        public Task<QuotaCheckResult> CheckAvailableAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(ForceExhausted
                ? new QuotaCheckResult(false, 1000, 1000, 1.0, "Monthly token quota exceeded.")
                : new QuotaCheckResult(true, 100_000, 100, 0.001));

        public Task RecordUsageAsync(AiUsageRecord record, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumePausedDocumentsAsync(Guid tenantId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class RecordingHubContext : IHubContext<AlertsHub>
    {
        public ConcurrentBag<(string GroupName, string Method, object?[] Args)> SentMessages { get; } = new();

        public IHubClients Clients => new RecordingHubClients(SentMessages);
        public IGroupManager Groups => new RecordingGroupManager();

        private sealed class RecordingHubClients(ConcurrentBag<(string GroupName, string Method, object?[] Args)> sent) : IHubClients
        {
            public IClientProxy All => NoOpProxy.Instance;
            public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => NoOpProxy.Instance;
            public IClientProxy Client(string connectionId) => NoOpProxy.Instance;
            public IClientProxy Clients(IReadOnlyList<string> connectionIds) => NoOpProxy.Instance;
            public IClientProxy Group(string groupName) => new RecordingProxy(groupName, sent);
            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => new RecordingProxy(groupName, sent);
            public IClientProxy Groups(IReadOnlyList<string> groupNames) => NoOpProxy.Instance;
            public IClientProxy User(string userId) => NoOpProxy.Instance;
            public IClientProxy Users(IReadOnlyList<string> userIds) => NoOpProxy.Instance;
        }

        private sealed class RecordingProxy(string groupName, ConcurrentBag<(string GroupName, string Method, object?[] Args)> sent) : IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                sent.Add((groupName, method, args));
                return Task.CompletedTask;
            }
        }

        private sealed class NoOpProxy : IClientProxy
        {
            public static readonly NoOpProxy Instance = new();
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }

    private sealed class NoOpEmailSender(TimeProvider clock) : IEmailSender
    {
        public Task<EmailSendResult> SendAsync(EmailSendRequest request, CancellationToken ct = default)
            => Task.FromResult(new EmailSendResult($"msg-{Guid.NewGuid():N}", clock.GetUtcNow()));
    }

    private sealed class NoOpJobClient : IBackgroundJobClient
    {
        public string Create(Job job, IState state) => Guid.NewGuid().ToString("N");
        public bool ChangeState(string jobId, IState state, string expectedState) => true;
    }

    private sealed class ScannerTestFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"sme_scanner_test_{Guid.NewGuid():N}.db");
        private readonly string _connectionString;
        private string? _adminToken;

        public ScannerTestFactory()
        {
            _connectionString = $"Data Source={_dbPath};Default Timeout=5";
            Clock = new TestTimeProvider();
            LlmClient = new CountingLlmClient();
            QuotaService = new ToggleQuotaService();
            HubClients = new RecordingHubContext();
        }

        public TestTimeProvider Clock { get; }
        public CountingLlmClient LlmClient { get; }
        public ToggleQuotaService QuotaService { get; }
        public RecordingHubContext HubClients { get; }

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
            var salesToken = await InviteAndAcceptAsync(ownerClient, anonClient, $"sales@{slug}.vn", WorkspaceRoles.SalesStaff, "Sales User");

            return new TenantRoleBundle(
                provisioned.Tenant.Id,
                ownerAuth.User.Id,
                ownerAuth.AccessToken,
                accToken,
                whToken,
                salesToken);
        }

        private async Task<string> EnsureAdminTokenAsync()
        {
            const string adminEmail = "scanner-platform-admin@sme.local";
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
            var loginResp = await client.PostAsJsonAsync("/api/v1/auth/login", new { email = adminEmail, password = adminPass });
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

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(Clock);
                services.RemoveAll<IAgentLlmClient>();
                services.AddSingleton<IAgentLlmClient>(LlmClient);
                services.RemoveAll<IQuotaService>();
                services.AddSingleton<IQuotaService>(QuotaService);
                services.RemoveAll<IHubContext<AlertsHub>>();
                services.AddSingleton<IHubContext<AlertsHub>>(HubClients);
                services.RemoveAll<IEmailSender>();
                services.AddSingleton<IEmailSender>(new NoOpEmailSender(Clock));
                services.RemoveAll<IBackgroundJobClient>();
                services.AddSingleton<IBackgroundJobClient>(new NoOpJobClient());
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

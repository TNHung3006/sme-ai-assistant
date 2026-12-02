using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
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
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using SmeAssistant.Modules.AnomalyAutomation.Abstractions;
using SmeAssistant.Modules.AnomalyAutomation.Contracts;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.Modules.AnomalyAutomation.Jobs;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.AnomalyAutomation.Services;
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
using UglyToad.PdfPig;

namespace SmeAssistant.IntegrationTests.AnomalyAutomation;

public sealed class ApprovalQueueAndIdempotencyTests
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
    public async Task CreatePurchaseRequest_BelowWarehouseQtyLimit_AllowsWarehouseManagerWithoutCostPrice()
    {
        await using var app = new AnomalyTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("PR Below Co", "pr-below-co", warehousePrMaxQtyLimit: 50);

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        using var whClient = app.CreateAuthorizedClient(tenant.WarehouseToken);

        var (warehouse, product, supplier, _) = await SeedErpEntitiesAsync(ownerClient, whClient, "SKU-PR-LOW", 120_000m, 180_000m, 4m);

        var payloadJson = JsonSerializer.Serialize(new
        {
            warehouseId = warehouse.Id,
            supplierId = supplier.Id,
            reason = "Low stock below limit",
            estimatedAmount = 2_400_000m,
            items = new[]
            {
                new
                {
                    productId = product.Id,
                    sku = product.Sku,
                    qtyRequested = 20m,
                    unitCost = 120_000m,
                    lineTotal = 2_400_000m
                }
            }
        });

        var proposalId = await CreateProposalViaServiceAsync(
            app,
            tenant.TenantId,
            ActionTypes.CreatePurchaseRequest,
            "Đề xuất nhập bổ sung SKU-PR-LOW",
            "Tồn kho xuống thấp, cần nhập thêm 20 cái.",
            payloadJson);

        // WarehouseManager views GET /api/v1/approvals & GET /api/v1/approvals/{id}: MUST NOT expose estimatedAmount or unitCost
        var listRaw = await whClient.GetStringAsync("/api/v1/approvals");
        AssertNoCostFields(listRaw);
        var list = JsonSerializer.Deserialize<List<ApprovalProposalDto>>(listRaw, JsonWebOptions)!;
        var itemDto = Assert.Single(list, p => p.Id == proposalId);
        Assert.False(itemDto.IsEscalated);
        Assert.Equal(ActionProposalStatuses.PendingApproval, itemDto.Status);

        var detailRaw = await whClient.GetStringAsync($"/api/v1/approvals/{proposalId}");
        AssertNoCostFields(detailRaw);

        // WarehouseManager edits qtyRequested from 20 -> 30 (still <= 50) and approves
        var approveResp = await whClient.PostAsJsonAsync($"/api/v1/approvals/{proposalId}/approve", new
        {
            editedPayload = new
            {
                warehouseId = warehouse.Id,
                supplierId = supplier.Id,
                reason = "Điều chỉnh lên 30 cái",
                items = new[]
                {
                    new { productId = product.Id, qtyRequested = 30m }
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, approveResp.StatusCode);
        var approved = (await approveResp.Content.ReadFromJsonAsync<ApprovalProposalDto>(JsonWebOptions))!;
        Assert.Equal(ActionProposalStatuses.Approved, approved.Status);
        Assert.Single(app.EnqueuedProposals, p => p.TenantId == tenant.TenantId && p.ProposalId == proposalId);

        // Execute Hangfire job
        await ExecuteJobAsync(app, tenant.TenantId, proposalId);

        // Verify proposal is Executed and real Approved PurchaseRequest (AiProposal) was created
        var afterDetail = (await ownerClient.GetFromJsonAsync<ApprovalProposalDto>($"/api/v1/approvals/{proposalId}", JsonWebOptions))!;
        Assert.Equal(ActionProposalStatuses.Executed, afterDetail.Status);
        Assert.NotNull(afterDetail.ExecutedAt);

        var ownerPrs = (await ownerClient.GetFromJsonAsync<List<PurchaseRequestFinancialDto>>("/api/v1/erp/purchase-requests", JsonWebOptions))!;
        var createdPr = Assert.Single(ownerPrs);
        Assert.Equal(PurchaseRequestStatuses.Approved, createdPr.Status);
        Assert.Equal(PurchaseRequestSources.AiProposal, createdPr.Source);
        Assert.Equal(30m, createdPr.TotalQty);
        Assert.Equal(3_600_000m, createdPr.EstimatedAmount);
        Assert.Equal(120_000m, Assert.Single(createdPr.Items).UnitCost);
    }

    [Fact]
    public async Task CreatePurchaseRequest_AboveWarehouseQtyLimit_RoutesToOwnerAndBlocksWarehouseManager()
    {
        await using var app = new AnomalyTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("PR Above Co", "pr-above-co", warehousePrMaxQtyLimit: 50);

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        using var whClient = app.CreateAuthorizedClient(tenant.WarehouseToken);

        var (warehouse, product, supplier, _) = await SeedErpEntitiesAsync(ownerClient, whClient, "SKU-PR-HIGH", 100_000m, 150_000m, 2m);

        var payloadJson = JsonSerializer.Serialize(new
        {
            warehouseId = warehouse.Id,
            supplierId = supplier.Id,
            estimatedAmount = 8_000_000m,
            items = new[]
            {
                new { productId = product.Id, qtyRequested = 80m, unitCost = 100_000m }
            }
        });

        var proposalId = await CreateProposalViaServiceAsync(
            app,
            tenant.TenantId,
            ActionTypes.CreatePurchaseRequest,
            "Đề xuất nhập lô lớn SKU-PR-HIGH",
            "Số lượng 80 vượt hạn mức 50 của quản lý kho.",
            payloadJson);

        // WarehouseManager sees proposal is escalated without cost fields, and gets 403 APPROVAL_ESCALATED_TO_OWNER on approve
        var whDetailRaw = await whClient.GetStringAsync($"/api/v1/approvals/{proposalId}");
        AssertNoCostFields(whDetailRaw);
        var whDetail = JsonSerializer.Deserialize<ApprovalProposalDto>(whDetailRaw, JsonWebOptions)!;
        Assert.True(whDetail.IsEscalated);
        Assert.Equal(WorkspaceRoles.Owner, whDetail.RequiredApproverRole);

        var whApproveResp = await whClient.PostAsync($"/api/v1/approvals/{proposalId}/approve", null);
        Assert.Equal(HttpStatusCode.Forbidden, whApproveResp.StatusCode);
        var whErrJson = await whApproveResp.Content.ReadAsStringAsync();
        Assert.Contains("APPROVAL_ESCALATED_TO_OWNER", whErrJson, StringComparison.Ordinal);

        // WarehouseManager also cannot bypass escalation by editing qty down to 20
        var whBypassResp = await whClient.PostAsJsonAsync($"/api/v1/approvals/{proposalId}/approve", new
        {
            editedPayload = new
            {
                warehouseId = warehouse.Id,
                items = new[] { new { productId = product.Id, qtyRequested = 20m } }
            }
        });
        Assert.Equal(HttpStatusCode.Forbidden, whBypassResp.StatusCode);
        Assert.Contains("APPROVAL_ESCALATED_TO_OWNER", await whBypassResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Owner sees full cost in payload and CAN approve
        var ownerDetailRaw = await ownerClient.GetStringAsync($"/api/v1/approvals/{proposalId}");
        Assert.Contains("estimatedAmount", ownerDetailRaw, StringComparison.Ordinal);
        Assert.Contains("unitCost", ownerDetailRaw, StringComparison.Ordinal);

        var ownerApproveResp = await ownerClient.PostAsync($"/api/v1/approvals/{proposalId}/approve", null);
        Assert.Equal(HttpStatusCode.OK, ownerApproveResp.StatusCode);

        await ExecuteJobAsync(app, tenant.TenantId, proposalId);

        var ownerPrs = (await ownerClient.GetFromJsonAsync<List<PurchaseRequestFinancialDto>>("/api/v1/erp/purchase-requests", JsonWebOptions))!;
        var createdPr = Assert.Single(ownerPrs);
        Assert.Equal(PurchaseRequestStatuses.Approved, createdPr.Status);
        Assert.Equal(80m, createdPr.TotalQty);
        Assert.Equal(8_000_000m, createdPr.EstimatedAmount);
    }

    [Fact]
    public async Task SendContractRenewalEmail_AllowsOwnerOnly_RejectsAccountant()
    {
        await using var app = new AnomalyTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Contract Co", "contract-co");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        using var accClient = app.CreateAuthorizedClient(tenant.AccountantToken);
        using var whClient = app.CreateAuthorizedClient(tenant.WarehouseToken);
        using var salesClient = app.CreateAuthorizedClient(tenant.SalesToken);

        var payloadJson = JsonSerializer.Serialize(new
        {
            toEmail = "partner@phatdat.vn",
            toName = "Đại lý Phát Đạt",
            subject = "Nhắc gia hạn hợp đồng HD-2026-01",
            body = "Kính gửi Quý đối tác, hợp đồng HD-2026-01 sắp hết hạn trong 15 ngày."
        });

        var proposalId = await CreateProposalViaServiceAsync(
            app,
            tenant.TenantId,
            ActionTypes.SendContractRenewalEmail,
            "Nhắc gia hạn hợp đồng HD-2026-01",
            "Hợp đồng sắp hết hạn.",
            payloadJson);

        // Accountant, WarehouseManager, and SalesStaff MUST be rejected with 403 Forbidden
        foreach (var forbiddenClient in new[] { accClient, whClient, salesClient })
        {
            var resp = await forbiddenClient.PostAsync($"/api/v1/approvals/{proposalId}/approve", null);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        Assert.Empty(app.EmailSender.SentEmails);

        // Owner approves and executes
        var ownerApprove = await ownerClient.PostAsync($"/api/v1/approvals/{proposalId}/approve", null);
        Assert.Equal(HttpStatusCode.OK, ownerApprove.StatusCode);

        await ExecuteJobAsync(app, tenant.TenantId, proposalId);

        var sent = Assert.Single(app.EmailSender.SentEmails);
        Assert.Equal("partner@phatdat.vn", sent.ToEmail);
        Assert.Equal("Contract Co (qua SME Assistant)", sent.FromDisplayName);
        Assert.Equal("reply@contract-co.vn", sent.ReplyToEmail);
    }

    [Fact]
    public async Task SendDebtReminderEmail_SetsTenantDisplayNameAndReplyToHeader_AndSupportsEditedBody()
    {
        await using var app = new AnomalyTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Công ty Minh An", "minh-an");

        using var accClient = app.CreateAuthorizedClient(tenant.AccountantToken);
        using var whClient = app.CreateAuthorizedClient(tenant.WarehouseToken);
        using var salesClient = app.CreateAuthorizedClient(tenant.SalesToken);

        var initialPayload = JsonSerializer.Serialize(new
        {
            toEmail = "debtor-old@khachhang.vn",
            toName = "Công ty ABC",
            subject = "Nhắc thanh toán hóa đơn INV-001",
            body = "Nội dung nháp ban đầu."
        });

        var proposalId = await CreateProposalViaServiceAsync(
            app,
            tenant.TenantId,
            ActionTypes.SendDebtReminderEmail,
            "Nhắc nợ hóa đơn quá hạn INV-001",
            "Hóa đơn quá hạn 12 ngày.",
            initialPayload);

        // WarehouseManager and SalesStaff cannot approve debt reminder email
        Assert.Equal(HttpStatusCode.Forbidden, (await whClient.PostAsync($"/api/v1/approvals/{proposalId}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await salesClient.PostAsync($"/api/v1/approvals/{proposalId}/approve", null)).StatusCode);

        // Accountant previews, edits recipient/subject/body, and approves
        var approveResp = await accClient.PostAsJsonAsync($"/api/v1/approvals/{proposalId}/approve", new
        {
            editedPayload = new
            {
                toEmail = "ketoan@khachhang.vn",
                toName = "Phòng Kế toán ABC",
                subject = "Thư nhắc thanh toán lần 2 - INV-001",
                body = "Kính gửi Phòng Kế toán ABC, vui lòng thanh toán số tiền 15.000.000 đ trước thứ Sáu."
            }
        });
        Assert.Equal(HttpStatusCode.OK, approveResp.StatusCode);

        await ExecuteJobAsync(app, tenant.TenantId, proposalId);

        var sent = Assert.Single(app.EmailSender.SentEmails);
        Assert.Equal("ketoan@khachhang.vn", sent.ToEmail);
        Assert.Equal("Thư nhắc thanh toán lần 2 - INV-001", sent.Subject);
        Assert.Contains("15.000.000 đ", sent.Body, StringComparison.Ordinal);
        Assert.Equal("Công ty Minh An (qua SME Assistant)", sent.FromDisplayName);
        Assert.Equal("reply@minh-an.vn", sent.ReplyToEmail);

        // Also verify PlatformSmtpEmailSender constructs a real MailMessage with From display name & Reply-To header
        var options = new EmailOptions
        {
            Host = "localhost",
            Port = 1025,
            FromEmail = "noreply@sme-assistant.local",
            FromName = "SME Assistant Platform"
        };
        using var mailMessage = PlatformSmtpEmailSender.BuildMailMessage(sent, options);
        Assert.Equal("noreply@sme-assistant.local", mailMessage.From!.Address);
        Assert.Equal("Công ty Minh An (qua SME Assistant)", mailMessage.From.DisplayName);
        var replyTo = Assert.Single(mailMessage.ReplyToList);
        Assert.Equal("reply@minh-an.vn", replyTo.Address);
    }

    [Fact]
    public async Task GenerateAndSendReport_ProducesAttachmentAndEmailsManager()
    {
        await using var app = new AnomalyTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Report Co", "report-co");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        using var accClient = app.CreateAuthorizedClient(tenant.AccountantToken);
        using var whClient = app.CreateAuthorizedClient(tenant.WarehouseToken);

        var (warehouse, activeProduct, _, customer) = await SeedErpEntitiesAsync(ownerClient, whClient, "REP-ACT", 50_000m, 100_000m, 30m);

        // Seed a second dead-stock product (in stock, 0 sales in 60+ days)
        var deadProdResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/products", new
        {
            sku = "REP-DEAD",
            name = "Hàng tồn chậm",
            category = "Hàng hóa",
            unit = "Cái",
            costPrice = 40_000m,
            salePrice = 75_000m,
            reorderPoint = 2m,
            leadTimeDays = 5
        });
        deadProdResp.EnsureSuccessStatusCode();
        var deadProduct = (await deadProdResp.Content.ReadFromJsonAsync<ProductFinancialDto>(JsonWebOptions))!;
        await whClient.PostAsJsonAsync("/api/v1/erp/inventory/adjustments", new
        {
            warehouseId = warehouse.Id,
            productId = deadProduct.Id,
            qtyDelta = 15m
        });

        // Create & confirm a sales order -> creates revenue + unpaid invoice
        var orderResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/orders", new
        {
            orderNo = "SO-REP-01",
            customerId = customer.Id,
            warehouseId = warehouse.Id,
            orderDate = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd"),
            items = new[] { new { productId = activeProduct.Id, qty = 5m } }
        });
        orderResp.EnsureSuccessStatusCode();
        var order = (await orderResp.Content.ReadFromJsonAsync<OrderFinancialDto>(JsonWebOptions))!;
        (await ownerClient.PostAsync($"/api/v1/erp/orders/{order.Id}/confirm", null)).EnsureSuccessStatusCode();

        // 1. Accountant approves financial/revenue XLSX report
        var xlsxProposalId = await CreateProposalViaServiceAsync(
            app,
            tenant.TenantId,
            ActionTypes.GenerateAndSendReport,
            "Báo cáo doanh thu & công nợ (.xlsx)",
            "Tổng hợp doanh thu và hóa đơn quá hạn.",
            JsonSerializer.Serialize(new
            {
                reportType = "revenue",
                format = "xlsx",
                toEmail = "ceo@report-co.vn"
            }));

        Assert.Equal(HttpStatusCode.OK, (await accClient.PostAsync($"/api/v1/approvals/{xlsxProposalId}/approve", null)).StatusCode);
        await ExecuteJobAsync(app, tenant.TenantId, xlsxProposalId);

        // 2. Accountant CANNOT approve non-financial inventory/dead-stock report (403 Forbidden); Owner CAN approve PDF dead-stock report
        var pdfProposalId = await CreateProposalViaServiceAsync(
            app,
            tenant.TenantId,
            ActionTypes.GenerateAndSendReport,
            "Báo cáo tồn kho & hàng tồn chậm (.pdf)",
            "Tổng hợp hàng tồn chậm 60 ngày.",
            JsonSerializer.Serialize(new
            {
                reportType = "dead_stock",
                format = "pdf",
                toEmail = "owner@report-co.vn"
            }));

        Assert.Equal(HttpStatusCode.Forbidden, (await accClient.PostAsync($"/api/v1/approvals/{pdfProposalId}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ownerClient.PostAsync($"/api/v1/approvals/{pdfProposalId}/approve", null)).StatusCode);
        await ExecuteJobAsync(app, tenant.TenantId, pdfProposalId);

        Assert.Equal(2, app.EmailSender.SentEmails.Count);

        var xlsxEmail = app.EmailSender.SentEmails[0];
        Assert.Equal("ceo@report-co.vn", xlsxEmail.ToEmail);
        var xlsxAtt = Assert.Single(xlsxEmail.Attachments!);
        Assert.EndsWith(".xlsx", xlsxAtt.FileName, StringComparison.OrdinalIgnoreCase);
        using (var wb = new XLWorkbook(new MemoryStream(xlsxAtt.Content)))
        {
            Assert.True(wb.Worksheets.Count >= 1);
            var textDump = string.Join(" ", wb.Worksheets.SelectMany(ws => ws.CellsUsed().Select(c => c.GetString())));
            Assert.Contains("500000", textDump.Replace(",", "").Replace(".", ""), StringComparison.Ordinal);
        }

        var pdfEmail = app.EmailSender.SentEmails[1];
        Assert.Equal("owner@report-co.vn", pdfEmail.ToEmail);
        var pdfAtt = Assert.Single(pdfEmail.Attachments!);
        Assert.EndsWith(".pdf", pdfAtt.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("%PDF-", System.Text.Encoding.ASCII.GetString(pdfAtt.Content, 0, 5), StringComparison.Ordinal);
        using (var pdfDoc = PdfDocument.Open(pdfAtt.Content))
        {
            var pdfText = string.Concat(pdfDoc.GetPages().Select(p => p.Text));
            Assert.Contains("REP-DEAD", pdfText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ConcurrentApproveAndHangfireRetry_ExecutesEmailSenderExactlyOnce()
    {
        await using var app = new AnomalyTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Concurrency Co", "concurrency-co");

        var proposalId = await CreateProposalViaServiceAsync(
            app,
            tenant.TenantId,
            ActionTypes.SendDebtReminderEmail,
            "Nhắc nợ song song",
            "Kiểm tra Review Focus #5 chống bấm đúp & retry trùng.",
            JsonSerializer.Serialize(new
            {
                toEmail = "customer@race.vn",
                subject = "Nhắc nợ INV-RACE-01",
                body = "Vui lòng thanh toán công nợ."
            }));

        // 1. Concurrent HTTP POST /approve calls on WAL-mode SQLite file DB
        var approveTasks = Enumerable.Range(0, 5).Select(_ => Task.Run(async () =>
        {
            using var client = app.CreateAuthorizedClient(tenant.OwnerToken);
            return await client.PostAsync($"/api/v1/approvals/{proposalId}/approve", null);
        })).ToArray();

        var responses = await Task.WhenAll(approveTasks);
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        var conflicts = responses.Where(r => r.StatusCode == HttpStatusCode.Conflict).ToList();
        Assert.Equal(4, conflicts.Count);
        foreach (var conflict in conflicts)
        {
            Assert.Contains("PROPOSAL_ALREADY_PROCESSED", await conflict.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // Exactly 1 Hangfire job enqueued
        Assert.Single(app.EnqueuedProposals, p => p.ProposalId == proposalId);

        // 2. Concurrent + sequential duplicate ExecuteApprovedProposalAsync invocations (simulating Hangfire retries)
        await Task.WhenAll(
            ExecuteJobAsync(app, tenant.TenantId, proposalId),
            ExecuteJobAsync(app, tenant.TenantId, proposalId));
        await ExecuteJobAsync(app, tenant.TenantId, proposalId);

        // 3. Even if status were somehow left Failed after receipt claim (simulated partial network timeout),
        //    calling ExecuteApprovedProposalAsync again with same execution_idempotency_key MUST NOT send a 2nd email!
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AnomalyAutomationDbContext>();
            await db.ExecuteInTenantTransactionAsync(tenant.TenantId, async ct =>
            {
                await db.ActionProposals
                    .Where(p => p.Id == proposalId && p.TenantId == tenant.TenantId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(p => p.Status, ActionProposalStatuses.Failed)
                        .SetProperty(p => p.ExecutedAt, (DateTimeOffset?)null),
                        ct);
                return true;
            });
        }
        await ExecuteJobAsync(app, tenant.TenantId, proposalId);

        Assert.Single(app.EmailSender.SentEmails);
    }

    [Fact]
    public async Task AuditLogs_PreventsUpdateOrDeleteAndRecordsApprovalTrail()
    {
        await using var app = new AnomalyTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Audit Alpha", "audit-alpha");
        var tenantB = await app.BootstrapTenantWithAllRolesAsync("Audit Beta", "audit-beta");

        using var ownerAClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var accAClient = app.CreateAuthorizedClient(tenantA.AccountantToken);
        using var whAClient = app.CreateAuthorizedClient(tenantA.WarehouseToken);
        using var ownerBClient = app.CreateAuthorizedClient(tenantB.OwnerToken);
        using var adminClient = app.CreateAuthorizedClient(await app.GetPlatformAdminTokenAsync());

        var approveProposalId = await CreateProposalViaServiceAsync(
            app,
            tenantA.TenantId,
            ActionTypes.SendDebtReminderEmail,
            "Audit Approve Test",
            "Ghi nhận audit approve & execute.",
            JsonSerializer.Serialize(new
            {
                toEmail = "a@audit.vn",
                subject = "Test Audit",
                body = "Body"
            }));

        var rejectProposalId = await CreateProposalViaServiceAsync(
            app,
            tenantA.TenantId,
            ActionTypes.SendContractRenewalEmail,
            "Audit Reject Test",
            "Ghi nhận audit reject.",
            JsonSerializer.Serialize(new
            {
                toEmail = "b@audit.vn",
                subject = "Test Reject",
                body = "Body"
            }));

        Assert.Equal(HttpStatusCode.OK, (await ownerAClient.PostAsync($"/api/v1/approvals/{approveProposalId}/approve", null)).StatusCode);
        await ExecuteJobAsync(app, tenantA.TenantId, approveProposalId);

        Assert.Equal(HttpStatusCode.OK, (await ownerAClient.PostAsJsonAsync($"/api/v1/approvals/{rejectProposalId}/reject", new
        {
            reason = "Chưa cần gửi lúc này"
        })).StatusCode);

        // Non-Owner workspace members get 403 on GET /api/v1/audit-logs
        Assert.Equal(HttpStatusCode.Forbidden, (await accAClient.GetAsync("/api/v1/audit-logs")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await whAClient.GetAsync("/api/v1/audit-logs")).StatusCode);

        // Owner A sees full approval trail for Tenant A, and Tenant B does NOT see Tenant A logs
        var tenantALogs = (await ownerAClient.GetFromJsonAsync<List<AuditLogDto>>("/api/v1/audit-logs", JsonWebOptions))!;
        Assert.All(tenantALogs, log => Assert.Equal(tenantA.TenantId, log.TenantId));
        Assert.Contains(tenantALogs, l => l.Action == "Proposal.Created" && l.EntityId == approveProposalId.ToString("D"));
        Assert.Contains(tenantALogs, l => l.Action == "Proposal.Approved" && l.EntityId == approveProposalId.ToString("D"));
        Assert.Contains(tenantALogs, l => l.Action == "Proposal.Executed" && l.EntityId == approveProposalId.ToString("D"));
        Assert.Contains(tenantALogs, l => l.Action == "Proposal.Rejected" && l.EntityId == rejectProposalId.ToString("D"));

        var tenantBLogs = (await ownerBClient.GetFromJsonAsync<List<AuditLogDto>>("/api/v1/audit-logs", JsonWebOptions))!;
        Assert.DoesNotContain(tenantBLogs, l => l.TenantId == tenantA.TenantId);

        // PlatformAdmin sees platform-wide audit logs
        var platformLogs = (await adminClient.GetFromJsonAsync<List<AuditLogDto>>("/api/v1/audit-logs", JsonWebOptions))!;
        Assert.Contains(platformLogs, l => l.TenantId == tenantA.TenantId && l.Action == "Proposal.Executed");
        Assert.Contains(platformLogs, l => l.TenantId == tenantB.TenantId);

        // EF Core immutability guard blocks Modified and Deleted on AuditLog
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AnomalyAutomationDbContext>();
            var mutableCtx = scope.ServiceProvider.GetRequiredService<MutableTenantContext>();
            mutableCtx.SetContext(tenantA.TenantId, tenantA.OwnerUserId, WorkspaceRoles.Owner);

            var existingLog = await db.AuditLogs.FirstAsync(l => l.TenantId == tenantA.TenantId);
            existingLog.Action = "Tampered.Action";
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());

            db.ChangeTracker.Clear();
            var toDelete = await db.AuditLogs.FirstAsync(l => l.TenantId == tenantA.TenantId);
            db.AuditLogs.Remove(toDelete);
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }

        // Static SQL check on database/scripts/02_rls_policies.sql
        var rlsPath = Path.Combine(GetRepoRoot(), "database", "scripts", "02_rls_policies.sql");
        var sql = File.ReadAllText(rlsPath);

        foreach (var table in new[] { "action_proposals", "action_execution_receipts", "audit_logs" })
        {
            Assert.Matches(new Regex($@"ALTER\s+TABLE\s+{table}\s+ENABLE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"ALTER\s+TABLE\s+{table}\s+FORCE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"CREATE\s+POLICY\s+\w+\s+ON\s+{table}\b", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"REVOKE\s+ALL\s+ON\b[^\n;]*\b{table}\b[^\n;]*\bFROM\b[^\n;]*ai_connector", RegexOptions.IgnoreCase), sql);
        }

        Assert.Matches(new Regex(@"GRANT\s+SELECT\s*,\s*INSERT\s+ON\s+audit_logs\s+TO\s+app_rw_role\s*;", RegexOptions.IgnoreCase), sql);
        Assert.DoesNotMatch(new Regex(@"GRANT\s+[^\n;]*\b(UPDATE|DELETE)\b[^\n;]*\bON\s+[^\n;]*\baudit_logs\b", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"CREATE\s+TRIGGER\s+\w+\s+BEFORE\s+UPDATE\s+OR\s+DELETE\s+ON\s+audit_logs\b", RegexOptions.IgnoreCase), sql);
    }

    [Fact]
    public async Task ExpireStaleProposals_MarksProposalsOlderThan7DaysAsExpired()
    {
        await using var app = new AnomalyTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Expiry Co", "expiry-co");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);

        var staleId = await CreateProposalViaServiceAsync(
            app,
            tenant.TenantId,
            ActionTypes.SendDebtReminderEmail,
            "Stale Proposal",
            "Will expire after 7 days.",
            JsonSerializer.Serialize(new { toEmail = "stale@co.vn", subject = "S", body = "B" }));

        // Advance clock 3 days and create a second fresh proposal
        app.Clock.Advance(TimeSpan.FromDays(3));

        var freshId = await CreateProposalViaServiceAsync(
            app,
            tenant.TenantId,
            ActionTypes.SendDebtReminderEmail,
            "Fresh Proposal",
            "Still valid.",
            JsonSerializer.Serialize(new { toEmail = "fresh@co.vn", subject = "F", body = "B" }));

        // Advance clock 4 days + 5 minutes (total 7d+5m for stale, 4d+5m for fresh)
        app.Clock.Advance(TimeSpan.FromDays(4).Add(TimeSpan.FromMinutes(5)));

        // Re-authenticate after advancing clock beyond 15m JWT lifetime
        using var refreshedOwnerClient = app.CreateAuthorizedClient(
            await app.LoginAsync("owner@expiry-co.vn", "MemberPass123!", tenant.TenantId));

        // Approving stale proposal directly returns 409 PROPOSAL_EXPIRED
        var staleApproveResp = await refreshedOwnerClient.PostAsync($"/api/v1/approvals/{staleId}/approve", null);
        Assert.Equal(HttpStatusCode.Conflict, staleApproveResp.StatusCode);
        Assert.Contains("PROPOSAL_EXPIRED", await staleApproveResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Run expiry job sweep
        using (var scope = app.Services.CreateScope())
        {
            var workflow = scope.ServiceProvider.GetRequiredService<IApprovalWorkflowService>();
            var expiredCount = await workflow.ExpireStaleProposalsAsync();
            Assert.Equal(1, expiredCount);
        }

        var staleDto = (await refreshedOwnerClient.GetFromJsonAsync<ApprovalProposalDto>($"/api/v1/approvals/{staleId}", JsonWebOptions))!;
        var freshDto = (await refreshedOwnerClient.GetFromJsonAsync<ApprovalProposalDto>($"/api/v1/approvals/{freshId}", JsonWebOptions))!;

        Assert.Equal(ActionProposalStatuses.Expired, staleDto.Status);
        Assert.Equal(ActionProposalStatuses.PendingApproval, freshDto.Status);
    }

    [Fact]
    public async Task RetryFailedProposal_AndDefaultWarehouseLimit100_AndTenantIsolation_WorkEndToEnd()
    {
        await using var app = new AnomalyTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Retry Alpha", "retry-alpha");
        var tenantB = await app.BootstrapTenantWithAllRolesAsync("Retry Beta", "retry-beta");

        // Clear warehouse_pr_max_qty_limit in Tenant A SettingsJson to verify default = 100
        using (var scope = app.Services.CreateScope())
        {
            var idDb = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var t = await idDb.Tenants.FirstAsync(x => x.Id == tenantA.TenantId);
            t.SettingsJson = "{}";
            await idDb.SaveChangesAsync();
        }

        using var ownerAClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var whAClient = app.CreateAuthorizedClient(tenantA.WarehouseToken);
        using var ownerBClient = app.CreateAuthorizedClient(tenantB.OwnerToken);

        var (wh, prod, sup, _) = await SeedErpEntitiesAsync(ownerAClient, whAClient, "DEF-100", 50_000m, 80_000m, 10m);

        var pr80Id = await CreateProposalViaServiceAsync(
            app, tenantA.TenantId, ActionTypes.CreatePurchaseRequest, "PR 80", "Within default 100",
            JsonSerializer.Serialize(new { warehouseId = wh.Id, supplierId = sup.Id, items = new[] { new { productId = prod.Id, qtyRequested = 80m } } }));
        var pr101Id = await CreateProposalViaServiceAsync(
            app, tenantA.TenantId, ActionTypes.CreatePurchaseRequest, "PR 101", "Exceeds default 100",
            JsonSerializer.Serialize(new { warehouseId = wh.Id, supplierId = sup.Id, items = new[] { new { productId = prod.Id, qtyRequested = 101m } } }));

        Assert.Equal(HttpStatusCode.OK, (await whAClient.PostAsync($"/api/v1/approvals/{pr80Id}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await whAClient.PostAsync($"/api/v1/approvals/{pr101Id}/approve", null)).StatusCode);

        // Tenant B cannot view, approve, reject, or retry Tenant A's proposals (404 NotFound)
        Assert.Equal(HttpStatusCode.NotFound, (await ownerBClient.GetAsync($"/api/v1/approvals/{pr101Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ownerBClient.PostAsync($"/api/v1/approvals/{pr101Id}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ownerBClient.PostAsJsonAsync($"/api/v1/approvals/{pr101Id}/reject", new { reason = "cross-tenant" })).StatusCode);

        // Fail-closed Global Query Filter check with empty ITenantContext
        using (var scope = app.Services.CreateScope())
        {
            var ctx = scope.ServiceProvider.GetRequiredService<MutableTenantContext>();
            ctx.Clear();
            var anomalyDb = scope.ServiceProvider.GetRequiredService<AnomalyAutomationDbContext>();
            Assert.Empty(await anomalyDb.ActionProposals.ToListAsync());
            Assert.Empty(await anomalyDb.ActionExecutionReceipts.ToListAsync());
            Assert.Empty(await anomalyDb.AuditLogs.ToListAsync());
        }

        // Proposal fails when recipient email is unresolvable -> transitions to Failed -> human edits & retries -> Executed
        var failedEmailId = await CreateProposalViaServiceAsync(
            app, tenantA.TenantId, ActionTypes.SendDebtReminderEmail, "Failing Email", "Will fail initially",
            JsonSerializer.Serialize(new { customerId = Guid.NewGuid(), subject = "Nhắc nợ", body = "Nội dung" }));

        Assert.Equal(HttpStatusCode.OK, (await ownerAClient.PostAsync($"/api/v1/approvals/{failedEmailId}/approve", null)).StatusCode);
        await ExecuteJobAsync(app, tenantA.TenantId, failedEmailId);

        var failedDto = (await ownerAClient.GetFromJsonAsync<ApprovalProposalDto>($"/api/v1/approvals/{failedEmailId}", JsonWebOptions))!;
        Assert.Equal(ActionProposalStatuses.Failed, failedDto.Status);
        Assert.False(string.IsNullOrWhiteSpace(failedDto.FailureReason));
        Assert.Empty(app.EmailSender.SentEmails);

        var retryResp = await ownerAClient.PostAsJsonAsync($"/api/v1/approvals/{failedEmailId}/retry", new
        {
            editedPayload = new
            {
                toEmail = "fixed-customer@retry.vn",
                subject = "Nhắc nợ (đã sửa email)",
                body = "Nội dung nhắc thanh toán."
            }
        });
        Assert.Equal(HttpStatusCode.OK, retryResp.StatusCode);
        var retriedDto = (await retryResp.Content.ReadFromJsonAsync<ApprovalProposalDto>(JsonWebOptions))!;
        Assert.Equal(ActionProposalStatuses.Approved, retriedDto.Status);
        Assert.Equal(1, retriedDto.RetryCount);

        await ExecuteJobAsync(app, tenantA.TenantId, failedEmailId);

        var executedAfterRetry = (await ownerAClient.GetFromJsonAsync<ApprovalProposalDto>($"/api/v1/approvals/{failedEmailId}", JsonWebOptions))!;
        Assert.Equal(ActionProposalStatuses.Executed, executedAfterRetry.Status);
        var sent = Assert.Single(app.EmailSender.SentEmails);
        Assert.Equal("fixed-customer@retry.vn", sent.ToEmail);
    }

    [Fact]
    public void ExecuteProposalJob_DisablesAutomaticRetry_InFavorOfExplicitRetryEndpoint()
    {
        var method = typeof(ExecuteProposalJob).GetMethod(nameof(ExecuteProposalJob.ExecuteAsync));
        Assert.NotNull(method);
        var retryAttr = method!.GetCustomAttribute<AutomaticRetryAttribute>();
        Assert.NotNull(retryAttr);
        Assert.Equal(0, retryAttr!.Attempts);
    }

    [Fact]
    public async Task TryClaimExecutionReceipt_UniqueViolationRace_RollsBackAndRecoversInFreshTransaction()
    {
        string? dbConnectionString = null;
        var raceInterceptor = new ReceiptRaceSimulationInterceptor(() => dbConnectionString!);
        var txTracker = new TransactionAuditInterceptor(ct => raceInterceptor.FlushPendingReceiptAsync(ct));

        await using var app = new AnomalyTestFactory(txTracker, raceInterceptor);
        dbConnectionString = app.ConnectionString;
        await app.InitializeAsync();

        var tenant = await app.BootstrapTenantWithAllRolesAsync("Race Recovery Co", "race-recovery-co");
        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);

        // Scenario A: concurrent worker wins receipt claim and already finished with Succeeded.
        var succeededRaceProposalId = await CreateProposalViaServiceAsync(
            app,
            tenant.TenantId,
            ActionTypes.SendDebtReminderEmail,
            "Race Succeeded Proposal",
            "Simulates 23505 race after winning worker succeeded.",
            JsonSerializer.Serialize(new
            {
                toEmail = "race-a@customer.vn",
                subject = "Nhắc nợ A",
                body = "Nội dung A"
            }));

        Assert.Equal(HttpStatusCode.OK, (await ownerClient.PostAsync($"/api/v1/approvals/{succeededRaceProposalId}/approve", null)).StatusCode);

        raceInterceptor.Arm(
            $"proposal:{succeededRaceProposalId:N}",
            ExecutionReceiptStatuses.Succeeded,
            "{\"messageId\":\"race-winner\"}");

        await ExecuteJobAsync(app, tenant.TenantId, succeededRaceProposalId);

        Assert.Equal(1, raceInterceptor.TriggeredCount);
        Assert.NotNull(raceInterceptor.LastAbortedTransactionId);
        var abortedTxId1 = raceInterceptor.LastAbortedTransactionId!.Value;
        Assert.Contains(abortedTxId1, txTracker.StartedTransactionIds);
        Assert.DoesNotContain(abortedTxId1, txTracker.CommittedTransactionIds);
        Assert.Contains(txTracker.CommittedTransactionIds, id => id != abortedTxId1);

        var afterSucceededRace = (await ownerClient.GetFromJsonAsync<ApprovalProposalDto>(
            $"/api/v1/approvals/{succeededRaceProposalId}",
            JsonWebOptions))!;
        Assert.Equal(ActionProposalStatuses.Executed, afterSucceededRace.Status);
        Assert.Equal("{\"messageId\":\"race-winner\"}", afterSucceededRace.ExecutionResultJson);
        Assert.Empty(app.EmailSender.SentEmails);

        // Scenario B: concurrent worker wins receipt claim with Claimed (in-flight/timeout);
        // recovery marks proposal Failed, then explicit /retry executes cleanly with a fresh idempotency key.
        var claimedRaceProposalId = await CreateProposalViaServiceAsync(
            app,
            tenant.TenantId,
            ActionTypes.SendDebtReminderEmail,
            "Race Claimed Proposal",
            "Simulates 23505 race where winning worker left receipt Claimed.",
            JsonSerializer.Serialize(new
            {
                toEmail = "race-b@customer.vn",
                subject = "Nhắc nợ B",
                body = "Nội dung B"
            }));

        Assert.Equal(HttpStatusCode.OK, (await ownerClient.PostAsync($"/api/v1/approvals/{claimedRaceProposalId}/approve", null)).StatusCode);

        raceInterceptor.Arm(
            $"proposal:{claimedRaceProposalId:N}",
            ExecutionReceiptStatuses.Claimed,
            null);

        await ExecuteJobAsync(app, tenant.TenantId, claimedRaceProposalId);

        Assert.Equal(2, raceInterceptor.TriggeredCount);
        Assert.NotNull(raceInterceptor.LastAbortedTransactionId);
        var abortedTxId2 = raceInterceptor.LastAbortedTransactionId!.Value;
        Assert.Contains(abortedTxId2, txTracker.StartedTransactionIds);
        Assert.DoesNotContain(abortedTxId2, txTracker.CommittedTransactionIds);

        var afterClaimedRace = (await ownerClient.GetFromJsonAsync<ApprovalProposalDto>(
            $"/api/v1/approvals/{claimedRaceProposalId}",
            JsonWebOptions))!;
        Assert.Equal(ActionProposalStatuses.Failed, afterClaimedRace.Status);
        Assert.Equal("Execution idempotency key was already claimed; manual retry required.", afterClaimedRace.FailureReason);
        Assert.Empty(app.EmailSender.SentEmails);

        // Explicit /retry creates a fresh idempotency key and executes cleanly
        var retryResp = await ownerClient.PostAsync($"/api/v1/approvals/{claimedRaceProposalId}/retry", null);
        Assert.Equal(HttpStatusCode.OK, retryResp.StatusCode);
        var retriedDto = (await retryResp.Content.ReadFromJsonAsync<ApprovalProposalDto>(JsonWebOptions))!;
        Assert.Equal(ActionProposalStatuses.Approved, retriedDto.Status);
        Assert.Equal(1, retriedDto.RetryCount);

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AnomalyAutomationDbContext>();
            var mutableCtx = scope.ServiceProvider.GetRequiredService<MutableTenantContext>();
            mutableCtx.SetContext(tenant.TenantId, tenant.OwnerUserId, WorkspaceRoles.Owner);
            var proposalRow = await db.ActionProposals.AsNoTracking().FirstAsync(p => p.Id == claimedRaceProposalId);
            Assert.Equal($"proposal:{claimedRaceProposalId:N}:retry:1", proposalRow.ExecutionIdempotencyKey);
        }

        await ExecuteJobAsync(app, tenant.TenantId, claimedRaceProposalId);

        var executedAfterRetry = (await ownerClient.GetFromJsonAsync<ApprovalProposalDto>(
            $"/api/v1/approvals/{claimedRaceProposalId}",
            JsonWebOptions))!;
        Assert.Equal(ActionProposalStatuses.Executed, executedAfterRetry.Status);
        var sent = Assert.Single(app.EmailSender.SentEmails);
        Assert.Equal("race-b@customer.vn", sent.ToEmail);
        Assert.Equal($"proposal:{claimedRaceProposalId:N}:retry:1", sent.IdempotencyKey);
    }

    [Fact]
    [Trait("Category", "PostgresDocker")]
    public async Task ForceRls_AndImmutableAuditTrigger_EnforceIsolationAndAppendOnlyInPostgres()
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

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var auditId = Guid.NewGuid();

        await using var rwConn = new NpgsqlConnection(appRwConnString);
        await rwConn.OpenAsync();

        await using (var tx = await rwConn.BeginTransactionAsync())
        {
            await using (var setCtx = new NpgsqlCommand(
                $"SELECT set_config('app.current_tenant_id', '{tenantA:D}', true);",
                rwConn, tx))
            {
                await setCtx.ExecuteNonQueryAsync();
            }

            await using (var ins = new NpgsqlCommand(
                """
                INSERT INTO audit_logs (id, tenant_id, actor_user_id, actor_type, action, entity_type, entity_id, occurred_at, created_at, updated_at)
                VALUES (@id, @tid, NULL, 'Human', 'Proposal.Approved', 'ActionProposal', '123', now(), now(), now());
                """,
                rwConn, tx))
            {
                ins.Parameters.AddWithValue("@id", auditId);
                ins.Parameters.AddWithValue("@tid", tenantA);
                await ins.ExecuteNonQueryAsync();
            }

            // UPDATE/DELETE under app_rw_role MUST fail (permission denied 42501 or trigger)
            await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var upd = new NpgsqlCommand(
                    "UPDATE audit_logs SET action = 'Tampered' WHERE id = @id;",
                    rwConn, tx);
                upd.Parameters.AddWithValue("@id", auditId);
                await upd.ExecuteNonQueryAsync();
            });

            await tx.CommitAsync();
        }

        // Cross-tenant RLS query under Tenant B returns 0 rows
        await using (var txB = await rwConn.BeginTransactionAsync())
        {
            await using (var setCtx = new NpgsqlCommand(
                $"SELECT set_config('app.current_tenant_id', '{tenantB:D}', true);",
                rwConn, txB))
            {
                await setCtx.ExecuteNonQueryAsync();
            }

            await using var cntCmd = new NpgsqlCommand("SELECT COUNT(*) FROM audit_logs;", rwConn, txB);
            Assert.Equal(0L, (long)(await cntCmd.ExecuteScalarAsync())!);
            await txB.CommitAsync();
        }
    }

    private static async Task<Guid> CreateProposalViaServiceAsync(
        AnomalyTestFactory app,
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

    private static async Task ExecuteJobAsync(AnomalyTestFactory app, Guid tenantId, Guid proposalId)
    {
        using var scope = app.Services.CreateScope();
        var job = scope.ServiceProvider.GetRequiredService<ExecuteProposalJob>();
        await job.ExecuteAsync(tenantId, proposalId, CancellationToken.None);
    }

    private static async Task<(WarehouseDto Warehouse, ProductFinancialDto Product, SupplierDto Supplier, CustomerDto Customer)>
        SeedErpEntitiesAsync(
            HttpClient ownerClient,
            HttpClient whClient,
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
            var adjResp = await whClient.PostAsJsonAsync("/api/v1/erp/inventory/adjustments", new
            {
                warehouseId = mainWh.Id,
                productId = product.Id,
                qtyDelta = initialQty
            });
            adjResp.EnsureSuccessStatusCode();
        }

        var supResp = await whClient.PostAsJsonAsync("/api/v1/erp/suppliers", new
        {
            code = $"NCC-{sku}",
            name = $"Nhà cung cấp {sku}",
            email = $"ncc-{sku.ToLowerInvariant()}@supplier.vn",
            paymentTermsDays = 30
        });
        supResp.EnsureSuccessStatusCode();
        var supplier = (await supResp.Content.ReadFromJsonAsync<SupplierDto>(JsonWebOptions))!;

        var custResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/customers", new
        {
            code = $"KH-{sku}",
            name = $"Khách hàng {sku}",
            email = $"kh-{sku.ToLowerInvariant()}@customer.vn",
            phone = "0909123456"
        });
        custResp.EnsureSuccessStatusCode();
        var customer = (await custResp.Content.ReadFromJsonAsync<CustomerDto>(JsonWebOptions))!;

        return (mainWh, product, supplier, customer);
    }

    private static void AssertNoCostFields(string json)
    {
        foreach (var forbidden in new[]
        {
            "estimatedAmount", "estimated_amount",
            "unitCost", "unit_cost",
            "lineTotal", "line_total",
            "costPrice", "cost_price"
        })
        {
            Assert.DoesNotContain(forbidden, json, StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed class TestTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class RecordingEmailSender : IEmailSender
    {
        private readonly TimeProvider _timeProvider;

        public RecordingEmailSender(TimeProvider timeProvider) => _timeProvider = timeProvider;

        public List<EmailSendRequest> SentEmails { get; } = [];
        private readonly object _gate = new();

        public Task<EmailSendResult> SendAsync(EmailSendRequest request, CancellationToken ct = default)
        {
            lock (_gate)
            {
                SentEmails.Add(request);
            }

            return Task.FromResult(new EmailSendResult(
                $"msg-{Guid.NewGuid():N}",
                _timeProvider.GetUtcNow()));
        }
    }

    private sealed class RecordingBackgroundJobClient : IBackgroundJobClient
    {
        public ConcurrentQueue<(Guid TenantId, Guid ProposalId)> EnqueuedProposals { get; } = new();

        public string Create(Job job, IState state)
        {
            if (job.Type == typeof(ExecuteProposalJob) &&
                job.Args.Count >= 2 &&
                job.Args[0] is Guid tenantId &&
                job.Args[1] is Guid proposalId)
            {
                EnqueuedProposals.Enqueue((tenantId, proposalId));
            }

            return Guid.NewGuid().ToString("N");
        }

        public bool ChangeState(string jobId, IState state, string expectedState) => true;
    }

    private sealed record TenantRoleBundle(
        Guid TenantId,
        Guid OwnerUserId,
        string OwnerToken,
        string AccountantToken,
        string WarehouseToken,
        string SalesToken);

    private sealed class TransactionAuditInterceptor : DbTransactionInterceptor
    {
        private readonly Func<CancellationToken, Task>? _onTransactionStartingAsync;

        public TransactionAuditInterceptor(Func<CancellationToken, Task>? onTransactionStartingAsync = null)
            => _onTransactionStartingAsync = onTransactionStartingAsync;

        public ConcurrentBag<Guid> StartedTransactionIds { get; } = new();
        public ConcurrentBag<Guid> CommittedTransactionIds { get; } = new();

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (_onTransactionStartingAsync is not null)
            {
                await _onTransactionStartingAsync(cancellationToken).ConfigureAwait(false);
            }

            return await base.TransactionStartingAsync(connection, eventData, result, cancellationToken).ConfigureAwait(false);
        }

        public override ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection,
            TransactionEndEventData eventData,
            DbTransaction result,
            CancellationToken cancellationToken = default)
        {
            StartedTransactionIds.Add(eventData.TransactionId);
            return base.TransactionStartedAsync(connection, eventData, result, cancellationToken);
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            CommittedTransactionIds.Add(eventData.TransactionId);
            return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }
    }

    private sealed class ReceiptRaceSimulationInterceptor : SaveChangesInterceptor
    {
        private readonly Func<string> _connectionStringFactory;
        private string? _targetKey;
        private string _winnerStatus = ExecutionReceiptStatuses.Succeeded;
        private string? _winnerResultJson;
        private int _armed;
        private ActionExecutionReceipt? _pendingCompetingReceipt;

        public ReceiptRaceSimulationInterceptor(Func<string> connectionStringFactory)
            => _connectionStringFactory = connectionStringFactory;

        public int TriggeredCount { get; private set; }
        public Guid? LastAbortedTransactionId { get; private set; }

        public void Arm(string targetIdempotencyKey, string winnerStatus, string? winnerResultJson)
        {
            _targetKey = targetIdempotencyKey;
            _winnerStatus = winnerStatus;
            _winnerResultJson = winnerResultJson;
            Interlocked.Exchange(ref _armed, 1);
        }

        public async Task FlushPendingReceiptAsync(CancellationToken ct)
        {
            var pending = Interlocked.Exchange(ref _pendingCompetingReceipt, null);
            if (pending is null)
            {
                return;
            }

            var tenantCtx = new MutableTenantContext();
            tenantCtx.SetContext(pending.TenantId, null, WorkspaceRoles.Owner);
            var options = new DbContextOptionsBuilder<AnomalyAutomationDbContext>()
                .UseSqlite(_connectionStringFactory())
                .Options;

            await using var competingDb = new AnomalyAutomationDbContext(options, tenantCtx);
            competingDb.ActionExecutionReceipts.Add(pending);
            await competingDb.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is AnomalyAutomationDbContext db &&
                _targetKey is not null &&
                Volatile.Read(ref _armed) == 1)
            {
                var addedReceipt = db.ChangeTracker.Entries<ActionExecutionReceipt>()
                    .FirstOrDefault(e => e.State == EntityState.Added &&
                        string.Equals(e.Entity.ExecutionIdempotencyKey, _targetKey, StringComparison.Ordinal));

                if (addedReceipt is not null && Interlocked.Exchange(ref _armed, 0) == 1)
                {
                    TriggeredCount++;
                    LastAbortedTransactionId = db.Database.CurrentTransaction?.TransactionId;

                    var entity = addedReceipt.Entity;
                    _pendingCompetingReceipt = new ActionExecutionReceipt
                    {
                        TenantId = entity.TenantId,
                        ProposalId = entity.ProposalId,
                        ExecutionIdempotencyKey = entity.ExecutionIdempotencyKey,
                        ActionType = entity.ActionType,
                        Status = _winnerStatus,
                        ResultJson = _winnerResultJson,
                        CreatedAt = entity.CreatedAt,
                        UpdatedAt = entity.UpdatedAt
                    };

                    throw new DbUpdateException(
                        "Simulated PostgreSQL unique constraint violation (23505).",
                        new PostgresException(
                            "duplicate key value violates unique constraint \"ix_action_execution_receipts_tenant_id_execution_idempotency_key\"",
                            "ERROR",
                            "ERROR",
                            PostgresErrorCodes.UniqueViolation));
                }
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class AnomalyTestFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"sme_anomaly_test_{Guid.NewGuid():N}.db");
        private readonly string _connectionString;
        private readonly IInterceptor[] _extraAnomalyInterceptors;
        private string? _adminToken;

        public AnomalyTestFactory(params IInterceptor[] extraAnomalyInterceptors)
        {
            _connectionString = $"Data Source={_dbPath};Default Timeout=5";
            _extraAnomalyInterceptors = extraAnomalyInterceptors;
            Clock = new TestTimeProvider();
            EmailSender = new RecordingEmailSender(Clock);
            JobClient = new RecordingBackgroundJobClient();
        }

        public string ConnectionString => _connectionString;

        public TestTimeProvider Clock { get; }
        public RecordingEmailSender EmailSender { get; }
        public RecordingBackgroundJobClient JobClient { get; }
        public IReadOnlyCollection<(Guid TenantId, Guid ProposalId)> EnqueuedProposals => JobClient.EnqueuedProposals;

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

        public async Task<string> GetPlatformAdminTokenAsync()
        {
            _adminToken ??= await EnsureAdminTokenAsync();
            return _adminToken;
        }

        public async Task<string> LoginAsync(string email, string password, Guid? tenantId = null)
        {
            using var client = CreateClient();
            var resp = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password, tenantId });
            resp.EnsureSuccessStatusCode();
            return (await resp.Content.ReadFromJsonAsync<AuthResponse>(JsonWebOptions))!.AccessToken;
        }

        public async Task<TenantRoleBundle> BootstrapTenantWithAllRolesAsync(
            string name,
            string slug,
            int warehousePrMaxQtyLimit = 50)
        {
            var adminToken = await GetPlatformAdminTokenAsync();
            using var adminClient = CreateAuthorizedClient(adminToken);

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
                warehousePrMaxQtyLimit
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
            const string adminEmail = "anomaly-platform-admin@sme.local";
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

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(Clock);
                services.RemoveAll<IEmailSender>();
                services.AddSingleton<IEmailSender>(EmailSender);
                services.RemoveAll<IBackgroundJobClient>();
                services.AddSingleton<IBackgroundJobClient>(JobClient);

                if (_extraAnomalyInterceptors.Length > 0)
                {
                    services.RemoveAll<DbContextOptions<AnomalyAutomationDbContext>>();
                    services.AddDbContext<AnomalyAutomationDbContext>((sp, opts) =>
                    {
                        opts.UseSqlite(_connectionString);
                        opts.AddInterceptors(
                            [sp.GetRequiredService<TenantSessionInterceptor>(), .. _extraAnomalyInterceptors]);
                    });
                }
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

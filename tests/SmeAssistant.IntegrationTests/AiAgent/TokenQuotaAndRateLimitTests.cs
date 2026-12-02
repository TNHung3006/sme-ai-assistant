using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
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
using SmeAssistant.Modules.AiAgent.Orchestration;
using SmeAssistant.Modules.AiAgent.Persistence;
using SmeAssistant.Modules.AnomalyAutomation.Contracts;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.DocumentRag.Contracts;
using SmeAssistant.Modules.DocumentRag.Domain;
using SmeAssistant.Modules.DocumentRag.Jobs;
using SmeAssistant.Modules.DocumentRag.Persistence;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.Modules.IdentityTenancy.Domain;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.IntegrationTests.AiAgent;

public sealed class TokenQuotaAndRateLimitTests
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
    public async Task Quota_At80Percent_EmitsWarningNotificationOncePerMonth()
    {
        var notifications = new RecordingNotificationDispatcher();
        await using var app = new QuotaTestFactory(services =>
        {
            services.RemoveAll<INotificationDispatcher>();
            services.AddSingleton<INotificationDispatcher>(notifications);
        });
        await app.InitializeAsync();

        var tenant = await app.BootstrapTenantAsync("Quota 80 Alpha", "quota-80-alpha", monthlyTokenQuota: 1_000L);

        using (var scope = app.Services.CreateScope())
        {
            var quota = scope.ServiceProvider.GetRequiredService<IQuotaService>();

            // 50% -> no warning
            await quota.RecordUsageAsync(new AiUsageRecord(
                tenant.TenantId, tenant.OwnerUserId, "CopilotChat", "gpt-4o-mini", 300, 200, 0, 0m));
            Assert.Empty(notifications.Messages);

            // 85% -> emits 80% Warning notification once
            await quota.RecordUsageAsync(new AiUsageRecord(
                tenant.TenantId, tenant.OwnerUserId, "CopilotChat", "gpt-4o-mini", 200, 150, 0, 0m));
            Assert.Single(notifications.Messages);
            Assert.Equal("Warning", notifications.Messages[0].Severity);
            Assert.Contains(WorkspaceRoles.Owner, notifications.Messages[0].TargetRoles);

            // 90% -> still only 1 notification for 80% this month
            await quota.RecordUsageAsync(new AiUsageRecord(
                tenant.TenantId, tenant.OwnerUserId, "CopilotChat", "gpt-4o-mini", 30, 20, 0, 0m));
            Assert.Single(notifications.Messages);

            // 100% -> emits 100% Critical notification once
            await quota.RecordUsageAsync(new AiUsageRecord(
                tenant.TenantId, tenant.OwnerUserId, "CopilotChat", "gpt-4o-mini", 60, 40, 0, 0m));
            Assert.Equal(2, notifications.Messages.Count);
            Assert.Equal("Critical", notifications.Messages[1].Severity);

            // 105% -> still only 2 notifications total (80% once, 100% once)
            await quota.RecordUsageAsync(new AiUsageRecord(
                tenant.TenantId, tenant.OwnerUserId, "CopilotChat", "gpt-4o-mini", 30, 20, 0, 0m));
            Assert.Equal(2, notifications.Messages.Count);
        }

        // Verify cost was auto-calculated when 0m was passed
        using var verifyScope = app.Services.CreateScope();
        var mutable = verifyScope.ServiceProvider.GetRequiredService<MutableTenantContext>();
        mutable.SetContext(tenant.TenantId, tenant.OwnerUserId, WorkspaceRoles.Owner);
        var aiDb = verifyScope.ServiceProvider.GetRequiredService<AiAgentDbContext>();
        var logs = await aiDb.AiUsageLogs.AsNoTracking().ToListAsync();
        Assert.Equal(5, logs.Count);
        Assert.All(logs, l => Assert.True(l.EstimatedCostUsd > 0m));
    }

    [Fact]
    public async Task Quota_At100Percent_SoftBlocksChatAndSetsNewDocToPausedQuota_WhileErpAndScannersContinue()
    {
        await using var app = new QuotaTestFactory(services =>
        {
            services.RemoveAll<IAgentLlmClient>();
            services.AddSingleton<IAgentLlmClient>(new SimpleTokenLlmClient(promptTokens: 300, completionTokens: 200));
        });
        await app.InitializeAsync();

        var tenant = await app.BootstrapTenantAsync("Quota 100 Alpha", "quota-100-alpha", monthlyTokenQuota: 500L);
        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);

        // Exhaust quota (500 / 500) via Copilot stream
        var sessionResp = await ownerClient.PostAsJsonAsync("/api/v1/copilot/sessions", new { title = "Exhaust turn" });
        Assert.Equal(HttpStatusCode.Created, sessionResp.StatusCode);
        var session = (await sessionResp.Content.ReadFromJsonAsync<ChatSessionDto>(JsonWebOptions))!;

        var firstTurnEvents = await SendStreamAndParseSseAsync(
            ownerClient,
            $"/api/v1/copilot/sessions/{session.Id}/messages/stream",
            new { message = "Báo cáo nhanh" });
        Assert.Equal("done", firstTurnEvents.Last().Event);

        // Next chat request at 100% quota -> soft-blocked with QUOTA_EXCEEDED error event
        var blockedTurnEvents = await SendStreamAndParseSseAsync(
            ownerClient,
            $"/api/v1/copilot/sessions/{session.Id}/messages/stream",
            new { message = "Hỏi tiếp khi hết hạn mức" });
        var errorEvent = Assert.Single(blockedTurnEvents, e => e.Event == "error");
        Assert.Contains("QUOTA_EXCEEDED", errorEvent.Data, StringComparison.Ordinal);

        // New document uploaded at 100% quota -> enters PausedQuota cleanly
        var doc = await UploadDocxAsync(ownerClient, "paused-policy.docx", BuildDocxBytes("Nội quy", "Nội dung tài liệu thử nghiệm."));
        using (var jobScope = app.Services.CreateScope())
        {
            var job = jobScope.ServiceProvider.GetRequiredService<IndexDocumentJob>();
            await job.ExecuteAsync(tenant.TenantId, doc.Id, CancellationToken.None);
        }

        var docGetResp = await ownerClient.GetAsync($"/api/v1/documents/{doc.Id}");
        docGetResp.EnsureSuccessStatusCode();
        var updatedDoc = (await docGetResp.Content.ReadFromJsonAsync<DocumentDto>(JsonWebOptions))!;
        Assert.Equal(DocumentStatuses.PausedQuota, updatedDoc.Status);

        // Zero impact on ERP CRUD & Anomaly Scanners
        var whResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/warehouses", new
        {
            code = "WH-100",
            name = "Kho Chính",
            address = "TP.HCM",
            isDefault = true
        });
        Assert.Equal(HttpStatusCode.Created, whResp.StatusCode);

        var prodResp = await ownerClient.PostAsJsonAsync("/api/v1/erp/products", new
        {
            sku = "SKU-ERP-100",
            name = "Sản phẩm ERP",
            category = "Vật tư",
            unit = "Cái",
            costPrice = 10_000m,
            salePrice = 20_000m,
            reorderPoint = 10m,
            leadTimeDays = 5
        });
        Assert.Equal(HttpStatusCode.Created, prodResp.StatusCode);

        var scanResp = await ownerClient.PostAsync("/api/v1/anomalies/run-now", null);
        Assert.Equal(HttpStatusCode.OK, scanResp.StatusCode);
    }

    [Fact]
    public async Task PlatformAdmin_IncreasingQuota_ResumesPausedQuotaDocumentsAutomatically()
    {
        var recordedJobs = new RecordingBackgroundJobClient();
        await using var app = new QuotaTestFactory(services =>
        {
            services.RemoveAll<IBackgroundJobClient>();
            services.AddSingleton<IBackgroundJobClient>(recordedJobs);
        });
        await app.InitializeAsync();

        var tenant = await app.BootstrapTenantAsync("Resume Quota Alpha", "resume-quota-alpha", monthlyTokenQuota: 500L);
        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        using var adminClient = app.CreateAuthorizedClient(app.AdminToken!);

        using (var scope = app.Services.CreateScope())
        {
            var quota = scope.ServiceProvider.GetRequiredService<IQuotaService>();
            await quota.RecordUsageAsync(new AiUsageRecord(
                tenant.TenantId, tenant.OwnerUserId, "CopilotChat", "gpt-4o-mini", 300, 200, 0, 0m));
        }

        var doc = await UploadDocxAsync(ownerClient, "resume-me.docx", BuildDocxBytes("Hợp đồng mẫu", "Điều khoản thanh toán trong 30 ngày."));
        using (var jobScope = app.Services.CreateScope())
        {
            var job = jobScope.ServiceProvider.GetRequiredService<IndexDocumentJob>();
            await job.ExecuteAsync(tenant.TenantId, doc.Id, CancellationToken.None);
        }

        var pausedDoc = await ownerClient.GetFromJsonAsync<DocumentDto>($"/api/v1/documents/{doc.Id}", JsonWebOptions);
        Assert.Equal(DocumentStatuses.PausedQuota, pausedDoc!.Status);

        recordedJobs.EnqueuedJobs.Clear();

        // PlatformAdmin increases monthly quota -> auto-resumes PausedQuota document
        var patchResp = await adminClient.PatchAsJsonAsync($"/api/v1/admin/tenants/{tenant.TenantId}/quota", new
        {
            monthlyTokenQuota = 5_000L
        });
        Assert.Equal(HttpStatusCode.OK, patchResp.StatusCode);

        var resumedDoc = await ownerClient.GetFromJsonAsync<DocumentDto>($"/api/v1/documents/{doc.Id}", JsonWebOptions);
        Assert.Equal(DocumentStatuses.Pending, resumedDoc!.Status);
        Assert.Null(resumedDoc.ErrorMessage);
        Assert.Contains(recordedJobs.EnqueuedJobs, j => j.Type == typeof(IndexDocumentJob));

        // Re-run IndexDocumentJob -> succeeds to Ready
        using (var jobScope = app.Services.CreateScope())
        {
            var job = jobScope.ServiceProvider.GetRequiredService<IndexDocumentJob>();
            await job.ExecuteAsync(tenant.TenantId, doc.Id, CancellationToken.None);
        }

        var readyDoc = await ownerClient.GetFromJsonAsync<DocumentDto>($"/api/v1/documents/{doc.Id}", JsonWebOptions);
        Assert.Equal(DocumentStatuses.Ready, readyDoc!.Status);
    }

    [Fact]
    public async Task RateLimiter_ThrottlesExcessiveChatRequestsPerTenantAndUser()
    {
        await using var app = new QuotaTestFactory(
            configureTestServices: services =>
            {
                services.RemoveAll<IAgentLlmClient>();
                services.AddSingleton<IAgentLlmClient>(new SimpleTokenLlmClient(10, 10));
            },
            configOverrides: new Dictionary<string, string?>
            {
                ["RateLimiting:CopilotPermitLimit"] = "2",
                ["RateLimiting:CopilotWindowSeconds"] = "60",
                ["RateLimiting:UploadPermitLimit"] = "2",
                ["RateLimiting:UploadWindowSeconds"] = "60"
            });
        await app.InitializeAsync();

        var tenantA = await app.BootstrapTenantAsync("Rate Alpha", "rate-alpha", 1_000_000L);
        var tenantB = await app.BootstrapTenantAsync("Rate Beta", "rate-beta", 1_000_000L);

        using var ownerAClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var salesAClient = app.CreateAuthorizedClient(tenantA.SalesToken);
        using var ownerBClient = app.CreateAuthorizedClient(tenantB.OwnerToken);

        var sessionA = (await (await ownerAClient.PostAsJsonAsync("/api/v1/copilot/sessions", new { title = "A1" }))
            .Content.ReadFromJsonAsync<ChatSessionDto>(JsonWebOptions))!;
        var sessionSalesA = (await (await salesAClient.PostAsJsonAsync("/api/v1/copilot/sessions", new { title = "SA1" }))
            .Content.ReadFromJsonAsync<ChatSessionDto>(JsonWebOptions))!;
        var sessionB = (await (await ownerBClient.PostAsJsonAsync("/api/v1/copilot/sessions", new { title = "B1" }))
            .Content.ReadFromJsonAsync<ChatSessionDto>(JsonWebOptions))!;

        // Owner A: 1st & 2nd pass, 3rd returns 429 RATE_LIMIT_EXCEEDED
        var r1 = await ownerAClient.PostAsJsonAsync($"/api/v1/copilot/sessions/{sessionA.Id}/messages/stream", new { message = "Hi 1" });
        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);

        var r2 = await ownerAClient.PostAsJsonAsync($"/api/v1/copilot/sessions/{sessionA.Id}/messages/stream", new { message = "Hi 2" });
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);

        var r3 = await ownerAClient.PostAsJsonAsync($"/api/v1/copilot/sessions/{sessionA.Id}/messages/stream", new { message = "Hi 3" });
        Assert.Equal(HttpStatusCode.TooManyRequests, r3.StatusCode);
        var body3 = await r3.Content.ReadAsStringAsync();
        Assert.Contains("RATE_LIMIT_EXCEEDED", body3, StringComparison.Ordinal);

        // Different user in same tenant (Sales A) still gets 200
        var rSalesA = await salesAClient.PostAsJsonAsync($"/api/v1/copilot/sessions/{sessionSalesA.Id}/messages/stream", new { message = "Sales Hi" });
        Assert.Equal(HttpStatusCode.OK, rSalesA.StatusCode);

        // Different tenant (Owner B) still gets 200
        var rOwnerB = await ownerBClient.PostAsJsonAsync($"/api/v1/copilot/sessions/{sessionB.Id}/messages/stream", new { message = "Tenant B Hi" });
        Assert.Equal(HttpStatusCode.OK, rOwnerB.StatusCode);

        // DocumentUploadLimit: Owner A 1st & 2nd pass (201), 3rd returns 429 RATE_LIMIT_EXCEEDED, Owner B still gets 201
        var docx = BuildDocxBytes("Rate Doc", "Nội dung kiểm thử giới hạn tải lên.");
        var u1 = await PostDocxRawAsync(ownerAClient, "u1.docx", docx);
        Assert.Equal(HttpStatusCode.Created, u1.StatusCode);
        var u2 = await PostDocxRawAsync(ownerAClient, "u2.docx", docx);
        Assert.Equal(HttpStatusCode.Created, u2.StatusCode);
        var u3 = await PostDocxRawAsync(ownerAClient, "u3.docx", docx);
        Assert.Equal(HttpStatusCode.TooManyRequests, u3.StatusCode);
        Assert.Contains("RATE_LIMIT_EXCEEDED", await u3.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var uB = await PostDocxRawAsync(ownerBClient, "ub.docx", docx);
        Assert.Equal(HttpStatusCode.Created, uB.StatusCode);
    }

    [Fact]
    public async Task RateLimiter_ThrottlesExcessiveAuthRequestsByIp()
    {
        await using var app = new QuotaTestFactory(
            configOverrides: new Dictionary<string, string?>
            {
                ["RateLimiting:AuthPermitLimit"] = "2",
                ["RateLimiting:AuthWindowSeconds"] = "60",
                ["ConnectionStrings:Redis"] = "localhost:6379"
            });
        await app.InitializeAsync(bootstrapAdmin: false);

        using var anonClient = app.CreateClient();

        // 1st & 2nd unauthenticated /auth/login attempts pass rate limiter (401 INVALID_CREDENTIALS)
        var login1 = await anonClient.PostAsJsonAsync("/api/v1/auth/login", new { email = "nobody@demo.vn", password = "wrong" });
        Assert.Equal(HttpStatusCode.Unauthorized, login1.StatusCode);

        var login2 = await anonClient.PostAsJsonAsync("/api/v1/auth/login", new { email = "nobody@demo.vn", password = "wrong" });
        Assert.Equal(HttpStatusCode.Unauthorized, login2.StatusCode);

        // 3rd attempt within window is throttled by AuthLimit (429 RATE_LIMIT_EXCEEDED)
        var login3 = await anonClient.PostAsJsonAsync("/api/v1/auth/login", new { email = "nobody@demo.vn", password = "wrong" });
        Assert.Equal(HttpStatusCode.TooManyRequests, login3.StatusCode);
        var body3 = await login3.Content.ReadAsStringAsync();
        Assert.Contains("RATE_LIMIT_EXCEEDED", body3, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AiUsageEndpoints_ReturnTenantAndPlatformUsageSummaries_AndRlsCoversUsageTables()
    {
        await using var app = new QuotaTestFactory();
        await app.InitializeAsync();

        var tenantA = await app.BootstrapTenantAsync("Usage Alpha", "usage-alpha", 10_000L);
        var tenantB = await app.BootstrapTenantAsync("Usage Beta", "usage-beta", 20_000L);

        using (var scope = app.Services.CreateScope())
        {
            var quota = scope.ServiceProvider.GetRequiredService<IQuotaService>();
            await quota.RecordUsageAsync(new AiUsageRecord(
                tenantA.TenantId, tenantA.OwnerUserId, "CopilotChat", "gpt-4o-mini", 400, 100, 0, 0m));
            await quota.RecordUsageAsync(new AiUsageRecord(
                tenantA.TenantId, null, "DocumentEmbedding", "text-embedding-3-small", 0, 0, 300, 0m));
            await quota.RecordUsageAsync(new AiUsageRecord(
                tenantB.TenantId, tenantB.OwnerUserId, "DocumentVisionOcr", "gpt-4o", 1_000, 500, 0, 0m));
        }

        using var ownerAClient = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var salesAClient = app.CreateAuthorizedClient(tenantA.SalesToken);
        using var adminClient = app.CreateAuthorizedClient(app.AdminToken!);

        // SalesStaff cannot view workspace AI usage
        var forbiddenResp = await salesAClient.GetAsync("/api/v1/workspace/ai-usage");
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenResp.StatusCode);

        // Owner A sees ONLY Tenant A usage
        var wsResp = await ownerAClient.GetAsync("/api/v1/workspace/ai-usage");
        Assert.Equal(HttpStatusCode.OK, wsResp.StatusCode);
        using (var wsDoc = JsonDocument.Parse(await wsResp.Content.ReadAsStringAsync()))
        {
            var root = wsDoc.RootElement;
            Assert.Equal(tenantA.TenantId, root.GetProperty("tenantId").GetGuid());
            Assert.Equal(10_000L, root.GetProperty("monthlyTokenQuota").GetInt64());
            Assert.Equal(800L, root.GetProperty("usedTokens").GetInt64());
            Assert.Equal(8.0, root.GetProperty("usagePercent").GetDouble(), precision: 2);
            Assert.True(root.GetProperty("estimatedCostUsd").GetDecimal() > 0m);
            var breakdown = root.GetProperty("breakdownByOperation");
            Assert.Equal(2, breakdown.GetArrayLength());
        }

        // Owner A cannot access PlatformAdmin endpoint
        var adminForbidden = await ownerAClient.GetAsync("/api/v1/admin/ai-usage");
        Assert.Equal(HttpStatusCode.Forbidden, adminForbidden.StatusCode);

        // PlatformAdmin sees aggregated usage across Tenant A & B
        var adminResp = await adminClient.GetAsync("/api/v1/admin/ai-usage");
        Assert.Equal(HttpStatusCode.OK, adminResp.StatusCode);
        using (var adminDoc = JsonDocument.Parse(await adminResp.Content.ReadAsStringAsync()))
        {
            var root = adminDoc.RootElement;
            Assert.Equal(2_300L, root.GetProperty("totalUsedTokens").GetInt64());
            var tenants = root.GetProperty("tenants").EnumerateArray().ToList();
            Assert.Contains(tenants, t => t.GetProperty("tenantId").GetGuid() == tenantA.TenantId && t.GetProperty("usedTokens").GetInt64() == 800L);
            Assert.Contains(tenants, t => t.GetProperty("tenantId").GetGuid() == tenantB.TenantId && t.GetProperty("usedTokens").GetInt64() == 1_500L);
        }

        // Fail-closed EF Core Global Query Filter check on AiUsageLogs & TenantQuotaAlerts
        using (var scope = app.Services.CreateScope())
        {
            var mutable = scope.ServiceProvider.GetRequiredService<MutableTenantContext>();
            mutable.Clear();
            var aiDb = scope.ServiceProvider.GetRequiredService<AiAgentDbContext>();
            Assert.Empty(await aiDb.AiUsageLogs.ToListAsync());
            Assert.Empty(await aiDb.TenantQuotaAlerts.ToListAsync());

            mutable.SetContext(tenantA.TenantId, tenantA.OwnerUserId, WorkspaceRoles.Owner);
            var tenantALogs = await aiDb.AiUsageLogs.ToListAsync();
            Assert.Equal(2, tenantALogs.Count);
            Assert.All(tenantALogs, l => Assert.Equal(tenantA.TenantId, l.TenantId));
        }

        // Verify 01_extensions_and_roles.sql hangfire schema & 02_rls_policies.sql RLS on usage tables
        var rootDir = GetRepoRoot();
        var bootstrapSql = await File.ReadAllTextAsync(Path.Combine(rootDir, "database", "scripts", "01_extensions_and_roles.sql"));
        Assert.Matches(new Regex(@"CREATE\s+SCHEMA\s+IF\s+NOT\s+EXISTS\s+hangfire\s*;", RegexOptions.IgnoreCase), bootstrapSql);
        Assert.Matches(new Regex(@"GRANT\s+USAGE,\s*CREATE\s+ON\s+SCHEMA\s+hangfire\s+TO\s+app_rw_role\s*;", RegexOptions.IgnoreCase), bootstrapSql);
        Assert.Matches(new Regex(@"REVOKE\s+ALL\s+ON\s+SCHEMA\s+hangfire\s+FROM\s+PUBLIC,\s*ai_connector,\s*ai_ro_owner,\s*ai_ro_accountant,\s*ai_ro_warehouse,\s*ai_ro_sales\s*;", RegexOptions.IgnoreCase), bootstrapSql);

        var rlsSql = await File.ReadAllTextAsync(Path.Combine(rootDir, "database", "scripts", "02_rls_policies.sql"));
        foreach (var table in new[] { "ai_usage_logs", "tenant_quota_alerts" })
        {
            Assert.Matches(new Regex($@"ALTER\s+TABLE\s+{table}\s+ENABLE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), rlsSql);
            Assert.Matches(new Regex($@"ALTER\s+TABLE\s+{table}\s+FORCE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), rlsSql);
            Assert.Contains($"REVOKE ALL ON", rlsSql, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(table, rlsSql, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SeedDemoScript_ContainsTwoTenantsAndFourRolesIdempotently()
    {
        var seedPath = Path.Combine(GetRepoRoot(), "database", "seed", "seed_demo_tenants.sql");
        Assert.True(File.Exists(seedPath), $"Missing seed script at {seedPath}");

        var sql = await File.ReadAllTextAsync(seedPath);

        Assert.Contains("PlatformAdmin", sql, StringComparison.Ordinal);
        Assert.Contains("Công ty TNHH Minh An", sql, StringComparison.Ordinal);
        Assert.Contains("Công ty CP Thịnh Phát", sql, StringComparison.Ordinal);

        foreach (var role in new[] { "Owner", "Accountant", "WarehouseManager", "SalesStaff" })
        {
            Assert.Contains($"'{role}'", sql, StringComparison.Ordinal);
        }

        foreach (var table in new[]
        {
            "tenants", "users", "tenant_memberships", "warehouses", "products",
            "inventory_balances", "customers", "suppliers", "sales_orders",
            "sales_order_items", "invoices", "contracts"
        })
        {
            Assert.Contains(table, sql, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("ON CONFLICT", sql, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<DocumentDto> UploadDocxAsync(HttpClient client, string fileName, byte[] docxBytes)
    {
        var resp = await PostDocxRawAsync(client, fileName, docxBytes);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<DocumentDto>(JsonWebOptions))!;
    }

    private static async Task<HttpResponseMessage> PostDocxRawAsync(HttpClient client, string fileName, byte[] docxBytes)
    {
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(docxBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(DocumentUploadLimits.DocxMimeType);
        form.Add(fileContent, "file", fileName);
        form.Add(new StringContent(Path.GetFileNameWithoutExtension(fileName)), "title");
        form.Add(new StringContent(DocumentTypes.Policy), "docType");
        form.Add(new StringContent(DocumentAccessLevels.PublicInternal), "accessLevel");

        return await client.PostAsync("/api/v1/documents", form);
    }

    private static byte[] BuildDocxBytes(string heading, string body)
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, true))
        {
            var mainPart = doc.AddMainDocumentPart();
            mainPart.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(
                new Body(
                    new Paragraph(new Run(new Text(heading))),
                    new Paragraph(new Run(new Text(body)))));
            mainPart.Document.Save();
        }

        return ms.ToArray();
    }

    private static async Task<List<(string Event, string Data)>> SendStreamAndParseSseAsync(
        HttpClient client,
        string url,
        object body)
    {
        var resp = await client.PostAsJsonAsync(url, body);
        resp.EnsureSuccessStatusCode();

        var raw = await resp.Content.ReadAsStringAsync();
        var events = new List<(string Event, string Data)>();
        var currentEvent = string.Empty;
        var currentData = new List<string>();

        foreach (var line in raw.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed.StartsWith("event:", StringComparison.Ordinal))
            {
                currentEvent = trimmed["event:".Length..].Trim();
            }
            else if (trimmed.StartsWith("data:", StringComparison.Ordinal))
            {
                currentData.Add(trimmed["data:".Length..].Trim());
            }
            else if (string.IsNullOrEmpty(trimmed) && !string.IsNullOrEmpty(currentEvent))
            {
                events.Add((currentEvent, string.Join("\n", currentData)));
                currentEvent = string.Empty;
                currentData.Clear();
            }
        }

        if (!string.IsNullOrEmpty(currentEvent))
        {
            events.Add((currentEvent, string.Join("\n", currentData)));
        }

        return events;
    }

    private sealed class RecordingNotificationDispatcher : INotificationDispatcher
    {
        public List<NotificationMessage> Messages { get; } = [];

        public Task DispatchAsync(NotificationMessage message, CancellationToken ct = default)
        {
            Messages.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingBackgroundJobClient : IBackgroundJobClient
    {
        public List<Job> EnqueuedJobs { get; } = [];

        public string Create(Job job, IState state)
        {
            EnqueuedJobs.Add(job);
            return Guid.NewGuid().ToString("N");
        }

        public bool ChangeState(string jobId, IState state, string expectedState) => true;
    }

    private sealed class SimpleTokenLlmClient(int promptTokens, int completionTokens) : IAgentLlmClient
    {
        public async IAsyncEnumerable<AgentLlmStreamChunk> StreamTurnAsync(
            IReadOnlyList<AgentLlmMessage> messages,
            Kernel kernel,
            bool allowToolCalls,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield return new AgentLlmStreamChunk(
                TextDelta: "Phản hồi thử nghiệm.",
                ModelName: "gpt-4o-mini",
                PromptTokens: promptTokens,
                CompletionTokens: completionTokens);
        }
    }

    private sealed record TenantBundle(
        Guid TenantId,
        Guid OwnerUserId,
        string OwnerToken,
        string SalesToken);

    private sealed class QuotaTestFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"sme_quota_test_{Guid.NewGuid():N}.db");
        private readonly string _storagePath = Path.Combine(Path.GetTempPath(), $"sme_quota_store_{Guid.NewGuid():N}");
        private readonly string _connectionString;
        private readonly Action<IServiceCollection>? _configureTestServices;
        private readonly IReadOnlyDictionary<string, string?>? _configOverrides;

        public string? AdminToken { get; private set; }

        public QuotaTestFactory(
            Action<IServiceCollection>? configureTestServices = null,
            IReadOnlyDictionary<string, string?>? configOverrides = null)
        {
            _connectionString = $"Data Source={_dbPath};Cache=Shared";
            _configureTestServices = configureTestServices;
            _configOverrides = configOverrides;
        }

        public async Task InitializeAsync(bool bootstrapAdmin = true)
        {
            await using var setupConn = new SqliteConnection(_connectionString);
            await setupConn.OpenAsync();
            await using (var walCmd = setupConn.CreateCommand())
            {
                walCmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
                await walCmd.ExecuteNonQueryAsync();
            }

            using var scope = Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IdentityDbContext>().Database.EnsureCreatedAsync();
            await scope.ServiceProvider.GetRequiredService<ErpDbContext>().GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
            await scope.ServiceProvider.GetRequiredService<DocumentRagDbContext>().GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
            await scope.ServiceProvider.GetRequiredService<AiAgentDbContext>().GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
            await scope.ServiceProvider.GetRequiredService<AnomalyAutomationDbContext>().GetService<IRelationalDatabaseCreator>().CreateTablesAsync();

            if (bootstrapAdmin)
            {
                AdminToken = await EnsureAdminTokenAsync();
            }
        }

        public HttpClient CreateAuthorizedClient(string accessToken)
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            return client;
        }

        public async Task<TenantBundle> BootstrapTenantAsync(string name, string slug, long monthlyTokenQuota)
        {
            using var adminClient = CreateAuthorizedClient(AdminToken!);
            var provisionResp = await adminClient.PostAsJsonAsync("/api/v1/admin/tenants", new
            {
                name,
                slug,
                plan = "Pro",
                timezone = "Asia/Ho_Chi_Minh",
                currencyCode = "VND",
                replyToEmail = $"reply@{slug}.vn",
                monthlyTokenQuota,
                ownerEmail = $"owner@{slug}.vn",
                warehousePrMaxQtyLimit = 50
            });
            provisionResp.EnsureSuccessStatusCode();
            var provisioned = (await provisionResp.Content.ReadFromJsonAsync<ProvisionTenantResponse>(JsonWebOptions))!;

            using var anonClient = CreateClient();
            var ownerAuth = await AcceptInvitationAsync(anonClient, provisioned.OwnerInvitation.InviteToken, "Owner User");
            using var ownerClient = CreateAuthorizedClient(ownerAuth.AccessToken);

            var inviteResp = await ownerClient.PostAsJsonAsync("/api/v1/workspace/invitations", new
            {
                email = $"sales@{slug}.vn",
                role = WorkspaceRoles.SalesStaff
            });
            inviteResp.EnsureSuccessStatusCode();
            var invite = (await inviteResp.Content.ReadFromJsonAsync<InviteMemberResponse>(JsonWebOptions))!;
            var salesAuth = await AcceptInvitationAsync(anonClient, invite.InviteToken, "Sales Staff");

            return new TenantBundle(provisioned.Tenant.Id, ownerAuth.User.Id, ownerAuth.AccessToken, salesAuth.AccessToken);
        }

        private async Task<string> EnsureAdminTokenAsync()
        {
            const string adminEmail = "quota-platform-admin@sme.local";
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
                var settings = new Dictionary<string, string?>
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
                };

                if (_configOverrides is not null)
                {
                    foreach (var kv in _configOverrides)
                    {
                        settings[kv.Key] = kv.Value;
                    }
                }

                config.AddInMemoryCollection(settings);
            });
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBackgroundJobClient>();
                services.AddSingleton<IBackgroundJobClient>(new RecordingBackgroundJobClient());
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
}

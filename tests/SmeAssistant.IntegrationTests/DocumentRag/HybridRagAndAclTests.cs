using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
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
using SmeAssistant.Modules.AiAgent.Persistence;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.DocumentRag.Contracts;
using SmeAssistant.Modules.DocumentRag.Domain;
using SmeAssistant.Modules.DocumentRag.Jobs;
using SmeAssistant.Modules.DocumentRag.Persistence;
using SmeAssistant.Modules.DocumentRag.Services;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.Modules.IdentityTenancy.Domain;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace SmeAssistant.IntegrationTests.DocumentRag;

public sealed class HybridRagAndAclTests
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
    public async Task HybridSearch_MatchesExactVietnameseContractCodeAndSemanticMeaningViaRrf()
    {
        await using var app = new HybridRagTestFactory(services =>
        {
            services.RemoveAll<IEmbeddingProvider>();
            services.AddSingleton<IEmbeddingProvider, SemanticConceptEmbeddingProvider>();
        });
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Hybrid RRF Alpha", "hybrid-rrf-alpha");
        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);

        var contractDocx = BuildDocxBytes(
            "Hợp đồng nguyên tắc HD-2026-PHATDAT",
            "Số hợp đồng: HD-2026-PHATDAT. Điều khoản chiết khấu thương mại 8% áp dụng cho đơn hàng thanh toán đúng hạn.");
        var semanticDocx = BuildDocxBytes(
            "Chính sách ưu đãi đại lý",
            "Quy định giảm giá bán sỉ và tỷ lệ hoa hồng ưu đãi theo doanh số quý cho khách hàng thân thiết.");
        var unrelatedDocx = BuildDocxBytes(
            "Quy trình kiểm kê kho",
            "Hướng dẫn kiểm đếm tồn kho định kỳ tại kho miền Bắc và lập phiếu nhập xuất.");

        var docContract = await UploadAndIndexDocxAsync(
            app, tenant.TenantId, ownerClient, "hd-phatdat.docx", contractDocx,
            "Hợp đồng Phát Đạt", DocumentTypes.Contract, DocumentAccessLevels.PublicInternal);
        var docSemantic = await UploadAndIndexDocxAsync(
            app, tenant.TenantId, ownerClient, "discount-policy.docx", semanticDocx,
            "Chính sách ưu đãi", DocumentTypes.Policy, DocumentAccessLevels.PublicInternal);
        var docUnrelated = await UploadAndIndexDocxAsync(
            app, tenant.TenantId, ownerClient, "warehouse-sop.docx", unrelatedDocx,
            "Quy trình kho", DocumentTypes.Sop, DocumentAccessLevels.PublicInternal);

        // 1. Exact contract code + accented Vietnamese query via HTTP endpoint
        var exactResp = await ownerClient.PostAsJsonAsync("/api/v1/documents/search", new
        {
            query = "HD-2026-PHATDAT điều khoản chiết khấu",
            topK = 6,
            minScore = 0.01
        });
        Assert.Equal(HttpStatusCode.OK, exactResp.StatusCode);
        var accentedHits = (await exactResp.Content.ReadFromJsonAsync<List<RagChunkHit>>(JsonWebOptions))!;

        Assert.NotEmpty(accentedHits);
        Assert.Equal(docContract.Id, accentedHits[0].DocumentId);
        Assert.True(accentedHits[0].KeywordScore > 0);
        Assert.True(accentedHits[0].VectorScore > 0);
        Assert.True(accentedHits[0].RrfScore >= accentedHits.Max(h => h.RrfScore));
        Assert.Contains(accentedHits, h => h.DocumentId == docSemantic.Id);
        Assert.DoesNotContain(accentedHits, h => h.DocumentId == docUnrelated.Id && h.RrfScore > accentedHits[0].RrfScore);

        // 2. Unaccented Vietnamese query (with đ -> d) must match accented Vietnamese chunk identically
        var unaccentedResp = await ownerClient.PostAsJsonAsync("/api/v1/documents/search", new
        {
            query = "dieu khoan chiet khau HD-2026-PHATDAT",
            topK = 6,
            minScore = 0.01
        });
        Assert.Equal(HttpStatusCode.OK, unaccentedResp.StatusCode);
        var unaccentedHits = (await unaccentedResp.Content.ReadFromJsonAsync<List<RagChunkHit>>(JsonWebOptions))!;

        Assert.NotEmpty(unaccentedHits);
        Assert.Equal(docContract.Id, unaccentedHits[0].DocumentId);
        Assert.True(unaccentedHits[0].KeywordScore > 0);

        // 3. Semantic-only query (no exact keyword overlap with "giảm giá bán sỉ") finds semanticDocx via vector branch of RRF
        var semanticResp = await ownerClient.PostAsJsonAsync("/api/v1/documents/search", new
        {
            query = "chính sách chiết khấu",
            topK = 6,
            minScore = 0.01
        });
        Assert.Equal(HttpStatusCode.OK, semanticResp.StatusCode);
        var semanticHits = (await semanticResp.Content.ReadFromJsonAsync<List<RagChunkHit>>(JsonWebOptions))!;
        Assert.Contains(semanticHits, h => h.DocumentId == docSemantic.Id && h.VectorScore > 0.5);
    }

    [Fact]
    public async Task HybridSearch_AsSalesStaff_NeverReturnsFinanceOrExecutiveConfidentialChunks()
    {
        await using var app = new HybridRagTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Hybrid ACL Alpha", "hybrid-acl-alpha");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        using var accountantClient = app.CreateAuthorizedClient(tenant.AccountantToken);
        using var salesClient = app.CreateAuthorizedClient(tenant.Sales1Token);

        const string sharedTerm = "CHIETKHAU2026";
        var pubDoc = await UploadAndIndexDocxAsync(
            app, tenant.TenantId, ownerClient, "public-guide.docx",
            BuildDocxBytes("Hướng dẫn chung", $"{sharedTerm} chính sách bán hàng công khai nội bộ."),
            "Public Guide", DocumentTypes.Policy, DocumentAccessLevels.PublicInternal);
        var salesDoc = await UploadAndIndexDocxAsync(
            app, tenant.TenantId, ownerClient, "sales-playbook.docx",
            BuildDocxBytes("Cẩm nang kinh doanh", $"{sharedTerm} bảng giá dành riêng cho phòng kinh doanh."),
            "Sales Playbook", DocumentTypes.Sop, DocumentAccessLevels.Sales);
        var finDoc = await UploadAndIndexDocxAsync(
            app, tenant.TenantId, ownerClient, "finance-audit.docx",
            BuildDocxBytes("Báo cáo kiểm toán tài chính", $"{sharedTerm} số liệu thuế và lợi nhuận ròng tuyệt mật phòng kế toán."),
            "Finance Audit", DocumentTypes.Invoice, DocumentAccessLevels.Finance);
        var execDoc = await UploadAndIndexDocxAsync(
            app, tenant.TenantId, ownerClient, "board-secret.docx",
            BuildDocxBytes("Nghị quyết Hội đồng quản trị", $"{sharedTerm} kế hoạch M&A và lương thưởng ban điều hành."),
            "Board Secret", DocumentTypes.Other, DocumentAccessLevels.ExecutiveConfidential);

        // SalesStaff sees ONLY PublicInternal + Sales
        var salesSearchResp = await salesClient.PostAsJsonAsync("/api/v1/documents/search", new { query = sharedTerm, topK = 8 });
        Assert.Equal(HttpStatusCode.OK, salesSearchResp.StatusCode);
        var salesHits = (await salesSearchResp.Content.ReadFromJsonAsync<List<RagChunkHit>>(JsonWebOptions))!;

        Assert.Contains(salesHits, h => h.DocumentId == pubDoc.Id);
        Assert.Contains(salesHits, h => h.DocumentId == salesDoc.Id);
        Assert.DoesNotContain(salesHits, h => h.DocumentId == finDoc.Id);
        Assert.DoesNotContain(salesHits, h => h.DocumentId == execDoc.Id);

        // Accountant sees ONLY PublicInternal + Finance
        var accSearchResp = await accountantClient.PostAsJsonAsync("/api/v1/documents/search", new { query = sharedTerm, topK = 8 });
        Assert.Equal(HttpStatusCode.OK, accSearchResp.StatusCode);
        var accHits = (await accSearchResp.Content.ReadFromJsonAsync<List<RagChunkHit>>(JsonWebOptions))!;

        Assert.Contains(accHits, h => h.DocumentId == pubDoc.Id);
        Assert.Contains(accHits, h => h.DocumentId == finDoc.Id);
        Assert.DoesNotContain(accHits, h => h.DocumentId == salesDoc.Id);
        Assert.DoesNotContain(accHits, h => h.DocumentId == execDoc.Id);

        // Owner sees all 4
        var ownerSearchResp = await ownerClient.PostAsJsonAsync("/api/v1/documents/search", new { query = sharedTerm, topK = 8 });
        Assert.Equal(HttpStatusCode.OK, ownerSearchResp.StatusCode);
        var ownerHits = (await ownerSearchResp.Content.ReadFromJsonAsync<List<RagChunkHit>>(JsonWebOptions))!;
        Assert.Equal(4, ownerHits.Select(h => h.DocumentId).Distinct().Count());
    }

    [Fact]
    public async Task HybridSearch_ExcludesSupersededVersionChunksAndSoftDeletedDocs()
    {
        await using var app = new HybridRagTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Version Search Alpha", "version-search-alpha");
        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);

        const string uniqueToken = "PHATDATV99";
        // Upload & index v1
        var v1 = await UploadAndIndexDocxAsync(
            app, tenant.TenantId, ownerClient, "contract-v1.docx",
            BuildDocxBytes("Phiên bản 1", $"{uniqueToken} giá cũ 100 triệu đồng điều khoản cũ."),
            "Hợp đồng v1", DocumentTypes.Contract, DocumentAccessLevels.PublicInternal);

        // Upload & index v2 in same version group -> v1 becomes IsLatest = false
        var v2Resp = await PostDocumentAsync(
            ownerClient,
            $"/api/v1/documents/{v1.VersionGroupId}/versions",
            "contract-v2.docx",
            DocumentUploadLimits.DocxMimeType,
            BuildDocxBytes("Phiên bản 2", $"{uniqueToken} giá mới 250 triệu đồng điều khoản cập nhật."),
            "Hợp đồng v2",
            DocumentTypes.Contract,
            DocumentAccessLevels.PublicInternal);
        Assert.Equal(HttpStatusCode.Created, v2Resp.StatusCode);
        var v2 = (await v2Resp.Content.ReadFromJsonAsync<DocumentDto>(JsonWebOptions))!;
        await RunIndexJobAsync(app, tenant.TenantId, v2.Id);

        // Upload & index another doc, then soft-delete it
        var deletedDoc = await UploadAndIndexDocxAsync(
            app, tenant.TenantId, ownerClient, "deleted-doc.docx",
            BuildDocxBytes("Tài liệu đã xóa", $"{uniqueToken} nội dung tài liệu sắp bị xóa."),
            "Tài liệu xóa", DocumentTypes.Other, DocumentAccessLevels.PublicInternal);
        var delResp = await ownerClient.DeleteAsync($"/api/v1/documents/{deletedDoc.Id}");
        Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);

        // Upload (not indexed -> Pending) doc with matching token
        var pendingResp = await PostDocumentAsync(
            ownerClient,
            "/api/v1/documents",
            "pending-doc.docx",
            DocumentUploadLimits.DocxMimeType,
            BuildDocxBytes("Chưa index", $"{uniqueToken} đang chờ xử lý."),
            "Pending Doc",
            DocumentTypes.Other,
            DocumentAccessLevels.PublicInternal);
        Assert.Equal(HttpStatusCode.Created, pendingResp.StatusCode);

        var searchResp = await ownerClient.PostAsJsonAsync("/api/v1/documents/search", new { query = uniqueToken, topK = 8 });
        Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode);
        var hits = (await searchResp.Content.ReadFromJsonAsync<List<RagChunkHit>>(JsonWebOptions))!;

        Assert.Single(hits);
        Assert.Equal(v2.Id, hits[0].DocumentId);
        Assert.Contains("250 triệu", hits[0].Excerpt, StringComparison.Ordinal);
        Assert.DoesNotContain(hits, h => h.DocumentId == v1.Id);
        Assert.DoesNotContain(hits, h => h.DocumentId == deletedDoc.Id);
    }

    [Fact]
    public async Task RedactCitations_WhenDocTightenedToConfidentialOrDeleted_MasksExcerptAndLink()
    {
        const string expectedRedactedMessage = "[Tài liệu đã bị xóa hoặc bạn không còn quyền truy cập]";

        await using var app = new HybridRagTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("Redact Alpha", "redact-alpha");
        var tenantB = await app.BootstrapTenantWithAllRolesAsync("Redact Beta", "redact-beta");

        using var ownerA = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var ownerB = app.CreateAuthorizedClient(tenantB.OwnerToken);

        var activeDoc = await UploadAndIndexDocxAsync(
            app, tenantA.TenantId, ownerA, "active-public.docx",
            BuildDocxBytes("Chính sách chung", "Nội dung hướng dẫn công khai vẫn còn hiệu lực."),
            "Active Public", DocumentTypes.Policy, DocumentAccessLevels.PublicInternal);

        var tightenedDoc = await UploadAndIndexDocxAsync(
            app, tenantA.TenantId, ownerA, "tightened-finance.docx",
            BuildDocxBytes("Báo cáo tài chính", "Số liệu doanh thu bí mật trước khi siết quyền."),
            "Tightened Finance", DocumentTypes.Invoice, DocumentAccessLevels.Finance);

        var deletedDoc = await UploadAndIndexDocxAsync(
            app, tenantA.TenantId, ownerA, "will-be-deleted.docx",
            BuildDocxBytes("Tài liệu cũ", "Thông tin hợp đồng đã bị xóa khỏi hệ thống."),
            "Deleted Doc", DocumentTypes.Contract, DocumentAccessLevels.PublicInternal);

        var crossTenantDoc = await UploadAndIndexDocxAsync(
            app, tenantB.TenantId, ownerB, "tenant-b-secret.docx",
            BuildDocxBytes("Tenant B", "Dữ liệu riêng của tenant B."),
            "Tenant B Doc", DocumentTypes.Policy, DocumentAccessLevels.PublicInternal);

        // Historical chat citations stored before tightening & deletion
        var storedCitations = new List<CitationDto>
        {
            new(activeDoc.Id, activeDoc.FileName, 1, "Chính sách chung", "Nội dung hướng dẫn công khai vẫn còn hiệu lực.", $"/api/v1/documents/{activeDoc.Id}/download"),
            new(tightenedDoc.Id, tightenedDoc.FileName, 1, "Báo cáo tài chính", "Số liệu doanh thu bí mật trước khi siết quyền.", $"/api/v1/documents/{tightenedDoc.Id}/download"),
            new(deletedDoc.Id, deletedDoc.FileName, 1, "Tài liệu cũ", "Thông tin hợp đồng đã bị xóa khỏi hệ thống.", $"/api/v1/documents/{deletedDoc.Id}/download"),
            new(crossTenantDoc.Id, crossTenantDoc.FileName, 1, "Tenant B", "Dữ liệu riêng của tenant B.", $"/api/v1/documents/{crossTenantDoc.Id}/download")
        };

        // Owner tightens finance doc -> ExecutiveConfidential, and soft-deletes deletedDoc
        var patchResp = await ownerA.PatchAsJsonAsync(
            $"/api/v1/documents/{tightenedDoc.Id}/access-level",
            new { accessLevel = DocumentAccessLevels.ExecutiveConfidential });
        Assert.Equal(HttpStatusCode.OK, patchResp.StatusCode);

        var delResp = await ownerA.DeleteAsync($"/api/v1/documents/{deletedDoc.Id}");
        Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);

        // Act as Accountant in Tenant A
        using (var scope = app.Services.CreateScope())
        {
            var tenantCtx = (MutableTenantContext)scope.ServiceProvider.GetRequiredService<ITenantContext>();
            tenantCtx.SetContext(tenantA.TenantId, Guid.NewGuid(), WorkspaceRoles.Accountant);
            var redactor = scope.ServiceProvider.GetRequiredService<ICitationRedactionService>();

            var accountantCitations = await redactor.RedactStaleCitationsAsync(storedCitations, WorkspaceRoles.Accountant);
            Assert.Equal(4, accountantCitations.Count);

            var cActive = accountantCitations[0];
            Assert.False(cActive.IsRedacted);
            Assert.Equal(activeDoc.FileName, cActive.FileName);
            Assert.Equal($"/api/v1/documents/{activeDoc.Id}/download", cActive.DownloadUrl);
            Assert.Equal("Nội dung hướng dẫn công khai vẫn còn hiệu lực.", cActive.Excerpt);

            var cTightened = accountantCitations[1];
            Assert.True(cTightened.IsRedacted);
            Assert.Equal(expectedRedactedMessage, cTightened.Excerpt);
            Assert.Null(cTightened.SectionTitle);
            Assert.Null(cTightened.DownloadUrl);
            Assert.Equal("[Đã ẩn]", cTightened.FileName);

            var cDeleted = accountantCitations[2];
            Assert.True(cDeleted.IsRedacted);
            Assert.Equal(expectedRedactedMessage, cDeleted.Excerpt);
            Assert.Null(cDeleted.SectionTitle);
            Assert.Null(cDeleted.DownloadUrl);
            Assert.Equal("[Đã ẩn]", cDeleted.FileName);

            var cCrossTenant = accountantCitations[3];
            Assert.True(cCrossTenant.IsRedacted);
            Assert.Equal(expectedRedactedMessage, cCrossTenant.Excerpt);
            Assert.Null(cCrossTenant.DownloadUrl);
            Assert.Equal("[Đã ẩn]", cCrossTenant.FileName);
        }

        // Act as Owner in Tenant A: still sees unredacted tightened ExecutiveConfidential doc, but sees redacted deleted doc!
        using (var scope = app.Services.CreateScope())
        {
            var tenantCtx = (MutableTenantContext)scope.ServiceProvider.GetRequiredService<ITenantContext>();
            tenantCtx.SetContext(tenantA.TenantId, Guid.NewGuid(), WorkspaceRoles.Owner);
            var redactor = scope.ServiceProvider.GetRequiredService<ICitationRedactionService>();

            var ownerCitations = await redactor.RedactStaleCitationsAsync(storedCitations, WorkspaceRoles.Owner);
            Assert.Equal(4, ownerCitations.Count);

            Assert.False(ownerCitations[0].IsRedacted);

            var cTightenedForOwner = ownerCitations[1];
            Assert.False(cTightenedForOwner.IsRedacted);
            Assert.Equal(tightenedDoc.FileName, cTightenedForOwner.FileName);
            Assert.Equal($"/api/v1/documents/{tightenedDoc.Id}/download", cTightenedForOwner.DownloadUrl);
            Assert.Equal("Số liệu doanh thu bí mật trước khi siết quyền.", cTightenedForOwner.Excerpt);

            var cDeletedForOwner = ownerCitations[2];
            Assert.True(cDeletedForOwner.IsRedacted);
            Assert.Equal(expectedRedactedMessage, cDeletedForOwner.Excerpt);
            Assert.Null(cDeletedForOwner.DownloadUrl);
            Assert.Equal("[Đã ẩn]", cDeletedForOwner.FileName);

            Assert.True(ownerCitations[3].IsRedacted);
        }
    }

    [Fact]
    public async Task ContractMetadataExtractor_ExtractsVietnameseContractFieldsFromIndexedChunks()
    {
        await using var app = new HybridRagTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Contract Extract Alpha", "contract-extract-alpha");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        using var accountantClient = app.CreateAuthorizedClient(tenant.AccountantToken);
        using var salesClient = app.CreateAuthorizedClient(tenant.Sales1Token);

        var contractBytes = BuildDocxBytes(
            "HỢP ĐỒNG CUNG CẤP DỊCH VỤ PHẦN MỀM",
            string.Join("\n",
                "Số hợp đồng: HD-2026-PHATDAT",
                "Bên A: Công ty TNHH Công Nghệ Việt",
                "Bên B: Công ty Cổ phần Thương Mại Phát Đạt",
                "Email: hopdong@phatdat.vn",
                "Hiệu lực từ ngày 01/03/2026 đến ngày 28/02/2027",
                "Giá trị hợp đồng: 450.000.000 VNĐ"));

        var financeContract = await UploadAndIndexDocxAsync(
            app, tenant.TenantId, ownerClient, "hd-2026-phatdat.docx", contractBytes,
            "Hợp đồng dịch vụ Phát Đạt", DocumentTypes.Contract, DocumentAccessLevels.Finance);

        var execContract = await UploadAndIndexDocxAsync(
            app, tenant.TenantId, ownerClient, "hd-exec.docx", contractBytes,
            "Hợp đồng mật ban giám đốc", DocumentTypes.Contract, DocumentAccessLevels.ExecutiveConfidential);

        // SalesStaff -> 403 Forbidden (FinanceAccess policy)
        var salesResp = await salesClient.GetAsync($"/api/v1/documents/{financeContract.Id}/contract-suggestion");
        Assert.Equal(HttpStatusCode.Forbidden, salesResp.StatusCode);

        // Accountant CANNOT access ExecutiveConfidential contract -> 403 Forbidden (live document ACL!)
        var accExecResp = await accountantClient.GetAsync($"/api/v1/documents/{execContract.Id}/contract-suggestion");
        Assert.Equal(HttpStatusCode.Forbidden, accExecResp.StatusCode);

        // Accountant CAN extract Finance contract metadata
        var accFinResp = await accountantClient.GetAsync($"/api/v1/documents/{financeContract.Id}/contract-suggestion");
        Assert.Equal(HttpStatusCode.OK, accFinResp.StatusCode);
        var suggestion = (await accFinResp.Content.ReadFromJsonAsync<ContractMetadataSuggestion>(JsonWebOptions))!;

        Assert.Equal(financeContract.Id, suggestion.DocumentId);
        Assert.Equal("HD-2026-PHATDAT", suggestion.ContractNo);
        Assert.Equal("HỢP ĐỒNG CUNG CẤP DỊCH VỤ PHẦN MỀM", suggestion.Title);
        Assert.Equal("Công ty Cổ phần Thương Mại Phát Đạt", suggestion.CounterpartyName);
        Assert.Equal("hopdong@phatdat.vn", suggestion.CounterpartyEmail);
        Assert.Equal(new DateOnly(2026, 3, 1), suggestion.StartDate);
        Assert.Equal(new DateOnly(2027, 2, 28), suggestion.EndDate);
        Assert.Equal(450_000_000m, suggestion.ContractValue);
    }

    [Fact]
    public void PostgresHybridRrfSql_PreFiltersByTenantAclIsLatestAndNotDeleted()
    {
        var sql = HybridRagSearchService.BuildPostgresHybridRrfSql();

        Assert.Contains("d.tenant_id = @tenantId", sql, StringComparison.Ordinal);
        Assert.Contains("d.deleted_at IS NULL", sql, StringComparison.Ordinal);
        Assert.Contains("d.is_latest = true", sql, StringComparison.Ordinal);
        Assert.Contains("d.status = 'Ready'", sql, StringComparison.Ordinal);
        Assert.Contains("d.access_level = ANY(@allowedLevels)", sql, StringComparison.Ordinal);
        Assert.Contains("<=>", sql, StringComparison.Ordinal);
        Assert.Contains("ts_rank_cd", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("unaccent", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("replace(replace(", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("'đ'", sql, StringComparison.Ordinal);
        Assert.Contains("'Đ'", sql, StringComparison.Ordinal);
        Assert.Contains("LIMIT 20", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("60", sql, StringComparison.Ordinal);

        // Pre-filtering CTE must appear BEFORE vector/FTS ranking CTEs
        var preFilterIndex = sql.IndexOf("d.access_level = ANY(@allowedLevels)", StringComparison.Ordinal);
        var vecRankIndex = sql.IndexOf("<=>", StringComparison.Ordinal);
        var ftsRankIndex = sql.IndexOf("ts_rank_cd", StringComparison.OrdinalIgnoreCase);
        Assert.True(preFilterIndex >= 0 && preFilterIndex < vecRankIndex, "ACL pre-filtering must occur before vector distance ranking.");
        Assert.True(preFilterIndex >= 0 && preFilterIndex < ftsRankIndex, "ACL pre-filtering must occur before FTS ranking.");

        // Verify 02_rls_policies.sql handles đ/Đ before unaccent
        var rlsScriptPath = Path.Combine(GetRepoRoot(), "database", "scripts", "02_rls_policies.sql");
        Assert.True(File.Exists(rlsScriptPath), $"Missing script at {rlsScriptPath}");
        var rlsSql = File.ReadAllText(rlsScriptPath);

        Assert.Matches(
            new Regex(@"unaccent\s*\(\s*'unaccent'\s*,\s*replace\s*\(\s*replace\s*\(.*?'đ'\s*,\s*'d'\s*\)\s*,\s*'Đ'\s*,\s*'D'\s*\)", RegexOptions.IgnoreCase | RegexOptions.Singleline),
            rlsSql);
    }

    private static async Task<DocumentDto> UploadAndIndexDocxAsync(
        HybridRagTestFactory app,
        Guid tenantId,
        HttpClient client,
        string fileName,
        byte[] docxBytes,
        string title,
        string docType,
        string accessLevel)
    {
        var resp = await PostDocumentAsync(
            client,
            "/api/v1/documents",
            fileName,
            DocumentUploadLimits.DocxMimeType,
            docxBytes,
            title,
            docType,
            accessLevel);
        resp.EnsureSuccessStatusCode();
        var doc = (await resp.Content.ReadFromJsonAsync<DocumentDto>(JsonWebOptions))!;
        await RunIndexJobAsync(app, tenantId, doc.Id);
        return doc;
    }

    private static async Task<HttpResponseMessage> PostDocumentAsync(
        HttpClient client,
        string url,
        string fileName,
        string mimeType,
        byte[] content,
        string title,
        string docType,
        string accessLevel)
    {
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(content);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
        form.Add(fileContent, "file", fileName);
        form.Add(new StringContent(title), "title");
        form.Add(new StringContent(docType), "docType");
        form.Add(new StringContent(accessLevel), "accessLevel");
        form.Add(new StringContent("false"), "forceVisionOcr");

        return await client.PostAsync(url, form);
    }

    private static async Task RunIndexJobAsync(HybridRagTestFactory app, Guid tenantId, Guid documentId)
    {
        using var scope = app.Services.CreateScope();
        var job = scope.ServiceProvider.GetRequiredService<IndexDocumentJob>();
        await job.ExecuteAsync(tenantId, documentId, CancellationToken.None);
    }

    private static byte[] BuildDocxBytes(string heading, string body)
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, true))
        {
            var mainPart = doc.AddMainDocumentPart();
            mainPart.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(new Body());
            var docBody = mainPart.Document.Body!;

            var headingPara = new Paragraph(
                new ParagraphProperties(new ParagraphStyleId { Val = "Heading1" }),
                new Run(new Text(heading)));
            docBody.AppendChild(headingPara);

            foreach (var line in body.Split('\n'))
            {
                docBody.AppendChild(new Paragraph(new Run(new Text(line))));
            }

            mainPart.Document.Save();
        }

        return ms.ToArray();
    }

    private sealed class SemanticConceptEmbeddingProvider : IEmbeddingProvider
    {
        public Task<float[]> EmbedAsync(string text, CancellationToken ct = default)
        {
            var normalized = VietnameseTextNormalizer.RemoveVietnameseDiacritics(text).ToLowerInvariant();
            var vec = new float[IEmbeddingProvider.Dimensions];

            // Axis 0: discount / chiết khấu / giảm giá / ưu đãi / hoa hồng
            if (normalized.Contains("chiet khau", StringComparison.Ordinal) ||
                normalized.Contains("giam gia", StringComparison.Ordinal) ||
                normalized.Contains("uu dai", StringComparison.Ordinal) ||
                normalized.Contains("hoa hong", StringComparison.Ordinal))
            {
                vec[0] += 1.0f;
            }

            // Axis 1: contract / hợp đồng
            if (normalized.Contains("hop dong", StringComparison.Ordinal) ||
                normalized.Contains("hd-2026-phatdat", StringComparison.Ordinal))
            {
                vec[1] += 0.8f;
            }

            // Axis 2: warehouse / kiểm kê / tồn kho
            if (normalized.Contains("kiem ke", StringComparison.Ordinal) ||
                normalized.Contains("ton kho", StringComparison.Ordinal))
            {
                vec[2] += 1.0f;
            }

            // Fallback small hash component so vectors are never all-zero
            vec[3] = 0.05f;

            var norm = MathF.Sqrt(vec.Sum(v => v * v));
            if (norm > 0)
            {
                for (var i = 0; i < vec.Length; i++)
                {
                    vec[i] /= norm;
                }
            }

            return Task.FromResult(vec);
        }
    }

    private sealed record TenantRoleBundle(
        Guid TenantId,
        string OwnerToken,
        string AccountantToken,
        string WarehouseToken,
        string Sales1Token);

    private sealed class HybridRagTestFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"sme_hybrid_test_{Guid.NewGuid():N}.db");
        private readonly string _storagePath = Path.Combine(Path.GetTempPath(), $"sme_hybrid_files_{Guid.NewGuid():N}");
        private readonly string _connectionString;
        private readonly Action<IServiceCollection>? _configureTestServices;
        private string? _adminToken;

        public HybridRagTestFactory(Action<IServiceCollection>? configureTestServices = null)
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
            const string adminEmail = "hybrid-platform-admin@sme.local";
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

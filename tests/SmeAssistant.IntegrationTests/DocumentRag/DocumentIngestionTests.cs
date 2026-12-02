using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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

public sealed class DocumentIngestionTests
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
    public async Task UploadNewVersion_MarksPreviousVersionIsLatestFalseOnlyAfterNewVersionIsReady()
    {
        await using var app = new DocumentRagTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Doc Version Alpha", "doc-ver-alpha");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);

        var pdfV1Bytes = BuildPdfBytes("Hop dong phien ban 1: Dieu khoan giao hang tieu chuan tai kho Ha Noi.");
        var uploadV1Resp = await PostDocumentAsync(
            ownerClient,
            "/api/v1/documents",
            "contract-v1.pdf",
            DocumentUploadLimits.PdfMimeType,
            pdfV1Bytes,
            title: "Hop dong Dich vu",
            docType: DocumentTypes.Contract,
            accessLevel: DocumentAccessLevels.Finance);

        Assert.Equal(HttpStatusCode.Created, uploadV1Resp.StatusCode);
        var docV1 = (await uploadV1Resp.Content.ReadFromJsonAsync<DocumentDto>(JsonWebOptions))!;
        Assert.Equal(1, docV1.VersionNumber);
        Assert.True(docV1.IsLatest);
        Assert.Equal(DocumentStatuses.Pending, docV1.Status);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(pdfV1Bytes)).ToLowerInvariant(), docV1.Sha256Hash);
        Assert.Contains(docV1.Id.ToString("D"), app.EnqueuedDocumentIds);

        // Execute indexing job for v1 -> Ready
        await RunIndexJobAsync(app, tenant.TenantId, docV1.Id);
        var v1AfterIndex = (await ownerClient.GetFromJsonAsync<DocumentDto>($"/api/v1/documents/{docV1.Id}", JsonWebOptions))!;
        Assert.Equal(DocumentStatuses.Ready, v1AfterIndex.Status);
        Assert.True(v1AfterIndex.IsLatest);
        Assert.True(v1AfterIndex.ChunkCount >= 1);

        // Upload v2 for same versionGroupId
        var pdfV2Bytes = BuildPdfBytes("Hop dong phien ban 2: Cap nhat gia tri hop dong va dieu khoan bao hanh 24 thang.");
        var uploadV2Resp = await PostDocumentAsync(
            ownerClient,
            $"/api/v1/documents/{docV1.VersionGroupId}/versions",
            "contract-v2.pdf",
            DocumentUploadLimits.PdfMimeType,
            pdfV2Bytes,
            title: "Hop dong Dich vu v2",
            docType: DocumentTypes.Contract,
            accessLevel: DocumentAccessLevels.Finance);

        Assert.Equal(HttpStatusCode.Created, uploadV2Resp.StatusCode);
        var docV2 = (await uploadV2Resp.Content.ReadFromJsonAsync<DocumentDto>(JsonWebOptions))!;
        Assert.Equal(docV1.VersionGroupId, docV2.VersionGroupId);
        Assert.Equal(2, docV2.VersionNumber);
        Assert.Equal(DocumentStatuses.Pending, docV2.Status);
        // CRITICAL: v2 MUST NOT become is_latest before it finishes indexing, and v1 MUST remain is_latest=true while v2 is Pending!
        Assert.False(docV2.IsLatest);

        var v1WhileV2Pending = (await ownerClient.GetFromJsonAsync<DocumentDto>($"/api/v1/documents/{docV1.Id}", JsonWebOptions))!;
        Assert.True(v1WhileV2Pending.IsLatest);

        // Execute indexing job for v2 -> Ready; only now does v1 flip to is_latest=false and v2 flip to is_latest=true
        await RunIndexJobAsync(app, tenant.TenantId, docV2.Id);

        var v1AfterV2Ready = (await ownerClient.GetFromJsonAsync<DocumentDto>($"/api/v1/documents/{docV1.Id}", JsonWebOptions))!;
        var v2AfterV2Ready = (await ownerClient.GetFromJsonAsync<DocumentDto>($"/api/v1/documents/{docV2.Id}", JsonWebOptions))!;

        Assert.False(v1AfterV2Ready.IsLatest);
        Assert.True(v2AfterV2Ready.IsLatest);
        Assert.Equal(DocumentStatuses.Ready, v2AfterV2Ready.Status);
    }

    [Fact]
    public async Task IndexDocument_EncryptedOrCorruptPdf_MarksFailedWithVietnameseErrorWithoutCrashingJob()
    {
        await using var app = new DocumentRagTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Corrupt Pdf Alpha", "corrupt-pdf-alpha");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);

        // Upload corrupted/invalid PDF bytes
        var corruptBytes = Encoding.UTF8.GetBytes("%PDF-1.7\nCORRUPT_ENCRYPTED_STREAM_NOT_VALID_PDF");
        var uploadResp = await PostDocumentAsync(
            ownerClient,
            "/api/v1/documents",
            "corrupt-encrypted.pdf",
            DocumentUploadLimits.PdfMimeType,
            corruptBytes,
            title: "Hop dong bi ma hoa",
            docType: DocumentTypes.Contract,
            accessLevel: DocumentAccessLevels.PublicInternal);

        Assert.Equal(HttpStatusCode.Created, uploadResp.StatusCode);
        var doc = (await uploadResp.Content.ReadFromJsonAsync<DocumentDto>(JsonWebOptions))!;

        // Must NOT throw unhandled exception to Hangfire
        await RunIndexJobAsync(app, tenant.TenantId, doc.Id);

        var updated = (await ownerClient.GetFromJsonAsync<DocumentDto>($"/api/v1/documents/{doc.Id}", JsonWebOptions))!;
        Assert.Equal(DocumentStatuses.Failed, updated.Status);
        Assert.False(string.IsNullOrWhiteSpace(updated.ErrorMessage));
        Assert.Contains("mã hóa", updated.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IndexDocument_WhenQuotaExhausted_MarksDocumentPausedQuota()
    {
        var exhaustedQuota = new ExhaustedQuotaService();
        await using var app = new DocumentRagTestFactory(services =>
        {
            services.RemoveAll<IQuotaService>();
            services.AddScoped<IQuotaService>(_ => exhaustedQuota);
        });
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Quota Alpha", "quota-alpha");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);

        // Low-text-density PDF triggers Vision OCR fallback which checks IQuotaService first
        var lowTextPdfBytes = BuildPdfBytes("Scan");
        var uploadResp = await PostDocumentAsync(
            ownerClient,
            "/api/v1/documents",
            "scanned-invoice.pdf",
            DocumentUploadLimits.PdfMimeType,
            lowTextPdfBytes,
            title: "Hoa don scan",
            docType: DocumentTypes.Invoice,
            accessLevel: DocumentAccessLevels.Finance);

        Assert.Equal(HttpStatusCode.Created, uploadResp.StatusCode);
        var doc = (await uploadResp.Content.ReadFromJsonAsync<DocumentDto>(JsonWebOptions))!;

        await RunIndexJobAsync(app, tenant.TenantId, doc.Id);

        var updated = (await ownerClient.GetFromJsonAsync<DocumentDto>($"/api/v1/documents/{doc.Id}", JsonWebOptions))!;
        Assert.Equal(DocumentStatuses.PausedQuota, updated.Status);
    }

    [Fact]
    public async Task UploadDocument_Exceeding25MbOrDisallowedMime_ReturnsValidationError()
    {
        await using var app = new DocumentRagTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Validation Alpha", "validation-alpha");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);

        // 1. Disallowed MIME / extension (.exe / text/plain)
        var disallowedResp = await PostDocumentAsync(
            ownerClient,
            "/api/v1/documents",
            "malware.exe",
            "application/octet-stream",
            Encoding.UTF8.GetBytes("MZ..."),
            title: "Invalid file",
            docType: DocumentTypes.Other,
            accessLevel: DocumentAccessLevels.PublicInternal);

        Assert.Equal(HttpStatusCode.BadRequest, disallowedResp.StatusCode);

        // 2. File exceeding 25 MB (25 * 1024 * 1024 + 1 bytes)
        var oversizedBytes = new byte[(25 * 1024 * 1024) + 1];
        var oversizedResp = await PostDocumentAsync(
            ownerClient,
            "/api/v1/documents",
            "too-large.pdf",
            DocumentUploadLimits.PdfMimeType,
            oversizedBytes,
            title: "Too large PDF",
            docType: DocumentTypes.Policy,
            accessLevel: DocumentAccessLevels.PublicInternal);

        Assert.Equal(HttpStatusCode.BadRequest, oversizedResp.StatusCode);
    }

    [Fact]
    public async Task ListAndDownloadDocuments_EnforcesRoleAclAndTenantIsolation()
    {
        await using var app = new DocumentRagTestFactory();
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("ACL Tenant A", "acl-tenant-a");
        var tenantB = await app.BootstrapTenantWithAllRolesAsync("ACL Tenant B", "acl-tenant-b");

        using var ownerA = app.CreateAuthorizedClient(tenantA.OwnerToken);
        using var financeA = app.CreateAuthorizedClient(tenantA.AccountantToken);
        using var warehouseA = app.CreateAuthorizedClient(tenantA.WarehouseToken);
        using var salesA = app.CreateAuthorizedClient(tenantA.Sales1Token);
        using var ownerB = app.CreateAuthorizedClient(tenantB.OwnerToken);

        var pubBytes = BuildPdfBytes("Public internal handbook content for all staff members.");
        var finBytes = BuildPdfBytes("Confidential finance tax audit report for Finance and Owner only.");
        var execBytes = BuildPdfBytes("Executive confidential board resolution for Owner only.");

        var pubDoc = await UploadAndReadAsync(ownerA, "public-sop.pdf", pubBytes, "Public SOP", DocumentTypes.Sop, DocumentAccessLevels.PublicInternal);
        var finDoc = await UploadAndReadAsync(ownerA, "finance-report.pdf", finBytes, "Finance Report", DocumentTypes.Policy, DocumentAccessLevels.Finance);
        var execDoc = await UploadAndReadAsync(ownerA, "board-memo.pdf", execBytes, "Board Memo", DocumentTypes.Other, DocumentAccessLevels.ExecutiveConfidential);

        // Owner sees all 3
        var ownerList = (await ownerA.GetFromJsonAsync<List<DocumentDto>>("/api/v1/documents", JsonWebOptions))!;
        Assert.Equal(3, ownerList.Count);

        // Accountant sees PublicInternal + Finance (NOT ExecutiveConfidential)
        var financeList = (await financeA.GetFromJsonAsync<List<DocumentDto>>("/api/v1/documents", JsonWebOptions))!;
        Assert.Equal(2, financeList.Count);
        Assert.Contains(financeList, d => d.Id == pubDoc.Id);
        Assert.Contains(financeList, d => d.Id == finDoc.Id);
        Assert.DoesNotContain(financeList, d => d.Id == execDoc.Id);

        // Sales sees ONLY PublicInternal (cannot download Finance or ExecutiveConfidential)
        var salesList = (await salesA.GetFromJsonAsync<List<DocumentDto>>("/api/v1/documents", JsonWebOptions))!;
        Assert.Single(salesList, d => d.Id == pubDoc.Id);

        var salesDownloadFin = await salesA.GetAsync($"/api/v1/documents/{finDoc.Id}/download");
        Assert.Equal(HttpStatusCode.Forbidden, salesDownloadFin.StatusCode);

        var warehouseDownloadExec = await warehouseA.GetAsync($"/api/v1/documents/{execDoc.Id}/download");
        Assert.Equal(HttpStatusCode.Forbidden, warehouseDownloadExec.StatusCode);

        // Accountant CAN download Finance doc and bytes match exactly
        var finDownload = await financeA.GetAsync($"/api/v1/documents/{finDoc.Id}/download");
        Assert.Equal(HttpStatusCode.OK, finDownload.StatusCode);
        var downloadedBytes = await finDownload.Content.ReadAsByteArrayAsync();
        Assert.Equal(finBytes, downloadedBytes);

        // Tenant B Owner sees 0 Tenant A documents and gets 404 when accessing Tenant A doc by ID
        var tenantBList = (await ownerB.GetFromJsonAsync<List<DocumentDto>>("/api/v1/documents", JsonWebOptions))!;
        Assert.Empty(tenantBList);
        var crossTenantGet = await ownerB.GetAsync($"/api/v1/documents/{pubDoc.Id}");
        Assert.Equal(HttpStatusCode.NotFound, crossTenantGet.StatusCode);

        // PATCH access-level is OwnerOnly
        var nonOwnerPatch = await financeA.PatchAsJsonAsync($"/api/v1/documents/{finDoc.Id}/access-level", new { accessLevel = DocumentAccessLevels.PublicInternal });
        Assert.Equal(HttpStatusCode.Forbidden, nonOwnerPatch.StatusCode);

        var ownerPatch = await ownerA.PatchAsJsonAsync($"/api/v1/documents/{finDoc.Id}/access-level", new { accessLevel = DocumentAccessLevels.PublicInternal });
        Assert.Equal(HttpStatusCode.OK, ownerPatch.StatusCode);

        // Now Sales can see finDoc
        var salesListAfterPatch = (await salesA.GetFromJsonAsync<List<DocumentDto>>("/api/v1/documents", JsonWebOptions))!;
        Assert.Equal(2, salesListAfterPatch.Count);

        // Soft-delete hides document from list/get while preserving DB row with deleted_at set
        var deleteResp = await ownerA.DeleteAsync($"/api/v1/documents/{pubDoc.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleteResp.StatusCode);

        var getDeleted = await ownerA.GetAsync($"/api/v1/documents/{pubDoc.Id}");
        Assert.Equal(HttpStatusCode.NotFound, getDeleted.StatusCode);

        using var scope = app.Services.CreateScope();
        var ragDb = scope.ServiceProvider.GetRequiredService<DocumentRagDbContext>();
        var rawRow = await ragDb.Documents.IgnoreQueryFilters().FirstOrDefaultAsync(d => d.Id == pubDoc.Id);
        Assert.NotNull(rawRow);
        Assert.NotNull(rawRow.DeletedAt);
    }

    [Fact]
    public void RlsPoliciesScript_EnablesAndForcesRlsOnDocumentTables()
    {
        var scriptPath = Path.Combine(GetRepoRoot(), "database", "scripts", "02_rls_policies.sql");
        Assert.True(File.Exists(scriptPath), $"Missing script at {scriptPath}");

        var sql = File.ReadAllText(scriptPath);
        foreach (var table in new[] { "documents", "document_chunks" })
        {
            Assert.Matches(new Regex($@"ALTER\s+TABLE\s+{table}\s+ENABLE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"ALTER\s+TABLE\s+{table}\s+FORCE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"CREATE\s+POLICY\s+tenant_isolation_{table}\s+ON\s+{table}\b", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"GRANT\s+SELECT,\s*INSERT,\s*UPDATE,\s*DELETE\s+ON\b[^;]*\b{table}\b[^;]*\bTO\s+app_rw_role\s*;", RegexOptions.IgnoreCase), sql);
            Assert.Matches(new Regex($@"REVOKE\s+ALL\s+ON\b[^;]*\b{table}\b[^;]*\bFROM\b[^;]*ai_connector", RegexOptions.IgnoreCase), sql);
        }

        Assert.Contains("unaccent", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("search_tsv", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("hnsw", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UploadAndVersion_NonOwnerUnauthorizedAccessLevel_Returns403Forbidden()
    {
        await using var app = new DocumentRagTestFactory();
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Acl Upload Alpha", "acl-upload-alpha");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);
        using var financeClient = app.CreateAuthorizedClient(tenant.AccountantToken);
        using var salesClient = app.CreateAuthorizedClient(tenant.Sales1Token);

        var pdfBytes = BuildPdfBytes("Document content for access level upload authorization verification.");

        // 1. SalesStaff cannot upload Finance or ExecutiveConfidential documents
        var salesUploadFin = await PostDocumentAsync(
            salesClient,
            "/api/v1/documents",
            "sales-trying-fin.pdf",
            DocumentUploadLimits.PdfMimeType,
            pdfBytes,
            title: "Unauthorized Finance Upload",
            docType: DocumentTypes.Invoice,
            accessLevel: DocumentAccessLevels.Finance);
        Assert.Equal(HttpStatusCode.Forbidden, salesUploadFin.StatusCode);

        var salesUploadExec = await PostDocumentAsync(
            salesClient,
            "/api/v1/documents",
            "sales-trying-exec.pdf",
            DocumentUploadLimits.PdfMimeType,
            pdfBytes,
            title: "Unauthorized Exec Upload",
            docType: DocumentTypes.Policy,
            accessLevel: DocumentAccessLevels.ExecutiveConfidential);
        Assert.Equal(HttpStatusCode.Forbidden, salesUploadExec.StatusCode);

        // 2. Accountant CAN upload Finance document
        var finDoc = await UploadAndReadAsync(
            financeClient,
            "fin-doc-v1.pdf",
            pdfBytes,
            "Finance Policy",
            DocumentTypes.Policy,
            DocumentAccessLevels.Finance);

        // 3. Accountant CANNOT escalate or change AccessLevel when uploading a new version
        var finEscalateResp = await PostDocumentAsync(
            financeClient,
            $"/api/v1/documents/{finDoc.VersionGroupId}/versions",
            "fin-doc-v2.pdf",
            DocumentUploadLimits.PdfMimeType,
            pdfBytes,
            title: "Finance Policy v2",
            docType: DocumentTypes.Policy,
            accessLevel: DocumentAccessLevels.ExecutiveConfidential);
        Assert.Equal(HttpStatusCode.Forbidden, finEscalateResp.StatusCode);

        var finDowngradeResp = await PostDocumentAsync(
            financeClient,
            $"/api/v1/documents/{finDoc.VersionGroupId}/versions",
            "fin-doc-v2-pub.pdf",
            DocumentUploadLimits.PdfMimeType,
            pdfBytes,
            title: "Finance Policy v2 Public",
            docType: DocumentTypes.Policy,
            accessLevel: DocumentAccessLevels.PublicInternal);
        Assert.Equal(HttpStatusCode.Forbidden, finDowngradeResp.StatusCode);

        // 4. Owner CAN change AccessLevel on a new version
        var ownerVersionResp = await PostDocumentAsync(
            ownerClient,
            $"/api/v1/documents/{finDoc.VersionGroupId}/versions",
            "fin-doc-v2-owner.pdf",
            DocumentUploadLimits.PdfMimeType,
            pdfBytes,
            title: "Finance Policy v2 Owner",
            docType: DocumentTypes.Policy,
            accessLevel: DocumentAccessLevels.ExecutiveConfidential);
        Assert.Equal(HttpStatusCode.Created, ownerVersionResp.StatusCode);
    }

    [Fact]
    public async Task IndexDocument_RecordsQuotaUsageForVisionOcrAndEmbeddings()
    {
        var recordingQuota = new RecordingQuotaService();
        await using var app = new DocumentRagTestFactory(services =>
        {
            services.RemoveAll<IQuotaService>();
            services.AddScoped<IQuotaService>(_ => recordingQuota);
            services.RemoveAll<IVisionPageExtractor>();
            services.AddScoped<IVisionPageExtractor>(_ => new ConfiguredStubVisionPageExtractor("Noi dung hoa don scan sau khi OCR trang 1."));
        });
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Quota Record Alpha", "quota-record-alpha");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);

        var lowTextPdfBytes = BuildPdfBytes("Scan");
        var doc = await UploadAndReadAsync(
            ownerClient,
            "scanned-record.pdf",
            lowTextPdfBytes,
            "Scanned Doc",
            DocumentTypes.Invoice,
            DocumentAccessLevels.Finance);

        await RunIndexJobAsync(app, tenant.TenantId, doc.Id);

        Assert.Contains(recordingQuota.Records, r =>
            r.TenantId == tenant.TenantId &&
            r.OperationType == "DocumentVisionOcr" &&
            r.PromptTokens > 0);

        Assert.Contains(recordingQuota.Records, r =>
            r.TenantId == tenant.TenantId &&
            r.OperationType == "DocumentEmbedding" &&
            r.EmbeddingTokens > 0);
    }

    [Fact]
    public async Task IndexDocument_WhenVisionUnconfigured_DoesNotRecordPhantomVisionUsageOrPlaceholderContent()
    {
        var recordingQuota = new RecordingQuotaService();
        await using var app = new DocumentRagTestFactory(services =>
        {
            services.RemoveAll<IQuotaService>();
            services.AddScoped<IQuotaService>(_ => recordingQuota);
        });
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("No Vision Alpha", "no-vision-alpha");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);

        var lowTextPdfBytes = BuildPdfBytes("Scan");
        var doc = await UploadAndReadAsync(
            ownerClient,
            "scanned-no-vision.pdf",
            lowTextPdfBytes,
            "Scanned Without Vision",
            DocumentTypes.Invoice,
            DocumentAccessLevels.Finance);

        await RunIndexJobAsync(app, tenant.TenantId, doc.Id);

        Assert.DoesNotContain(recordingQuota.Records, r => r.OperationType == "DocumentVisionOcr");

        using var scope = app.Services.CreateScope();
        var tenantCtx = (MutableTenantContext)scope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenantCtx.SetContext(tenant.TenantId, null, WorkspaceRoles.Owner);
        var ragDb = scope.ServiceProvider.GetRequiredService<DocumentRagDbContext>();
        var chunks = await ragDb.DocumentChunks.AsNoTracking().Where(c => c.DocumentId == doc.Id).ToListAsync();
        Assert.DoesNotContain(chunks, c => c.Content.Contains("Vision LLM endpoint not configured", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task IndexDocument_WhenTransientExceptionOccurs_MarksFailedInsteadOfStuckIndexing()
    {
        await using var app = new DocumentRagTestFactory(services =>
        {
            services.RemoveAll<IEmbeddingProvider>();
            services.AddScoped<IEmbeddingProvider>(_ => new ThrowingEmbeddingProvider());
        });
        await app.InitializeAsync();
        var tenant = await app.BootstrapTenantWithAllRolesAsync("Transient Fail Alpha", "transient-fail-alpha");

        using var ownerClient = app.CreateAuthorizedClient(tenant.OwnerToken);

        var validPdfBytes = BuildPdfBytes("Hop dong cung cap dich vu voi day du noi dung van ban hop le de trich xuat.");
        var doc = await UploadAndReadAsync(
            ownerClient,
            "transient-fail.pdf",
            validPdfBytes,
            "Transient Fail Doc",
            DocumentTypes.Contract,
            DocumentAccessLevels.PublicInternal);

        // Must NOT leave status stuck in Indexing or crash the job
        await RunIndexJobAsync(app, tenant.TenantId, doc.Id);

        var updated = (await ownerClient.GetFromJsonAsync<DocumentDto>($"/api/v1/documents/{doc.Id}", JsonWebOptions))!;
        Assert.Equal(DocumentStatuses.Failed, updated.Status);
        Assert.False(string.IsNullOrWhiteSpace(updated.ErrorMessage));
        Assert.Contains("Lỗi tạm thời", updated.ErrorMessage, StringComparison.Ordinal);
    }

    private sealed class ConfiguredStubVisionPageExtractor : IVisionPageExtractor
    {
        private readonly string _text;

        public ConfiguredStubVisionPageExtractor(string text)
        {
            _text = text;
        }

        public bool IsConfigured => true;

        public Task<string> ExtractPageTextAsync(byte[] pdfBytes, int pageNumber, Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(_text);
    }

    private sealed class ThrowingEmbeddingProvider : IEmbeddingProvider
    {
        public Task<float[]> EmbedAsync(string text, CancellationToken ct = default)
            => throw new HttpRequestException("Simulated transient 503 embedding outage.");
    }

    private static async Task<DocumentDto> UploadAndReadAsync(
        HttpClient client,
        string fileName,
        byte[] bytes,
        string title,
        string docType,
        string accessLevel)
    {
        var resp = await PostDocumentAsync(client, "/api/v1/documents", fileName, DocumentUploadLimits.PdfMimeType, bytes, title, docType, accessLevel);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<DocumentDto>(JsonWebOptions))!;
    }

    private static async Task<HttpResponseMessage> PostDocumentAsync(
        HttpClient client,
        string url,
        string fileName,
        string mimeType,
        byte[] content,
        string title,
        string docType,
        string accessLevel,
        bool forceVisionOcr = false)
    {
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(content);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
        form.Add(fileContent, "file", fileName);
        form.Add(new StringContent(title), "title");
        form.Add(new StringContent(docType), "docType");
        form.Add(new StringContent(accessLevel), "accessLevel");
        form.Add(new StringContent(forceVisionOcr ? "true" : "false"), "forceVisionOcr");

        return await client.PostAsync(url, form);
    }

    private static async Task RunIndexJobAsync(DocumentRagTestFactory app, Guid tenantId, Guid documentId)
    {
        using var scope = app.Services.CreateScope();
        var job = scope.ServiceProvider.GetRequiredService<IndexDocumentJob>();
        await job.ExecuteAsync(tenantId, documentId, CancellationToken.None);
    }

    private static byte[] BuildPdfBytes(string text)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        page.AddText(text, 12, new UglyToad.PdfPig.Core.PdfPoint(40, 750), font);
        return builder.Build();
    }

    private sealed class ExhaustedQuotaService : IQuotaService
    {
        public Task<QuotaCheckResult> CheckAvailableAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(new QuotaCheckResult(false, 1000, 1000, 1.0, "Monthly AI token quota exhausted."));

        public Task RecordUsageAsync(AiUsageRecord record, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task ResumePausedDocumentsAsync(Guid tenantId, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private sealed class RecordingQuotaService : IQuotaService
    {
        public List<AiUsageRecord> Records { get; } = [];

        public Task<QuotaCheckResult> CheckAvailableAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(new QuotaCheckResult(true, 1_000_000, 0, 0.0));

        public Task RecordUsageAsync(AiUsageRecord record, CancellationToken ct = default)
        {
            Records.Add(record);
            return Task.CompletedTask;
        }

        public Task ResumePausedDocumentsAsync(Guid tenantId, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private sealed record TenantRoleBundle(
        Guid TenantId,
        string OwnerToken,
        string AccountantToken,
        string WarehouseToken,
        string Sales1Token);

    private sealed class DocumentRagTestFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"sme_doc_test_{Guid.NewGuid():N}.db");
        private readonly string _storagePath = Path.Combine(Path.GetTempPath(), $"sme_doc_files_{Guid.NewGuid():N}");
        private readonly string _connectionString;
        private readonly Action<IServiceCollection>? _configureTestServices;
        private string? _adminToken;

        public List<string> EnqueuedDocumentIds { get; } = [];

        public DocumentRagTestFactory(Action<IServiceCollection>? configureTestServices = null)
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
            const string adminEmail = "rag-platform-admin@sme.local";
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
                services.AddSingleton<IBackgroundJobClient>(new RecordingBackgroundJobClient(EnqueuedDocumentIds));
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

    private sealed class RecordingBackgroundJobClient : IBackgroundJobClient
    {
        private readonly List<string> _enqueuedDocumentIds;

        public RecordingBackgroundJobClient(List<string> enqueuedDocumentIds)
        {
            _enqueuedDocumentIds = enqueuedDocumentIds;
        }

        public string Create(Job job, IState state)
        {
            if (job.Args.Count >= 2 && job.Args[1] is Guid docId)
            {
                _enqueuedDocumentIds.Add(docId.ToString("D"));
            }

            return Guid.NewGuid().ToString("N");
        }

        public bool ChangeState(string jobId, IState state, string expectedState) => true;
    }
}

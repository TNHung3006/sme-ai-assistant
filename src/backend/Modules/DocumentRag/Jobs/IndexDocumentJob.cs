using System.Text.Json;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Pgvector;
using SmeAssistant.Modules.DocumentRag.Contracts;
using SmeAssistant.Modules.DocumentRag.Domain;
using SmeAssistant.Modules.DocumentRag.Persistence;
using SmeAssistant.Modules.DocumentRag.Services;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Diagnostics;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.DocumentRag.Jobs;

public sealed class IndexDocumentJob
{
    private const string CorruptOrEncryptedVietnameseError =
        "Tài liệu bị mã hóa/đặt mật khẩu hoặc bị hỏng định dạng, không thể đọc nội dung.";
    private const string TransientFailureVietnameseError =
        "Lỗi tạm thời khi xử lý tài liệu; vui lòng tải lại hoặc thử lại sau.";

    private readonly DocumentRagDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly IDocumentStorage _storage;
    private readonly IDocumentParser _parser;
    private readonly IStructureAwareChunker _chunker;
    private readonly IEmbeddingProvider _embeddingProvider;
    private readonly IQuotaService _quotaService;
    private readonly IAuditWriter _auditWriter;
    private readonly TimeProvider _timeProvider;

    public IndexDocumentJob(
        DocumentRagDbContext db,
        ITenantContext tenantContext,
        IDocumentStorage storage,
        IDocumentParser parser,
        IStructureAwareChunker chunker,
        IEmbeddingProvider embeddingProvider,
        IQuotaService quotaService,
        IAuditWriter auditWriter,
        TimeProvider timeProvider)
    {
        _db = db;
        _tenantContext = tenantContext;
        _storage = storage;
        _parser = parser;
        _chunker = chunker;
        _embeddingProvider = embeddingProvider;
        _quotaService = quotaService;
        _auditWriter = auditWriter;
        _timeProvider = timeProvider;
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteAsync(Guid tenantId, Guid documentId, CancellationToken ct = default)
    {
        using var activity = SmeAssistantDiagnostics.ActivitySource.StartActivity("Hangfire.IndexDocument");
        activity?.SetTag("tenant.id", tenantId);
        activity?.SetTag("document.id", documentId);

        var startNow = _timeProvider.GetUtcNow();

        var docSnapshot = await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var doc = await _db.Documents
                .FirstOrDefaultAsync(d => d.Id == documentId && d.TenantId == tenantId && d.DeletedAt == null, token)
                .ConfigureAwait(false);

            if (doc is null)
            {
                return null;
            }

            doc.Status = DocumentStatuses.Indexing;
            doc.ErrorMessage = null;
            doc.UpdatedAt = startNow;
            doc.Version++;
            await _db.SaveChangesAsync(token).ConfigureAwait(false);

            return new { doc.StorageKey, doc.MimeType, doc.ForceVisionOcr };
        }, ct).ConfigureAwait(false);

        if (docSnapshot is null)
        {
            return;
        }

        ParsedDocument parsed;
        IReadOnlyList<TextChunk> chunks;
        List<(TextChunk Chunk, float[] Embedding)> embeddedChunks;

        try
        {
            await using var stream = await _storage.OpenReadAsync(docSnapshot.StorageKey, ct).ConfigureAwait(false);

            parsed = await RunInTenantContextAsync(
                tenantId,
                () => _parser.ParseAsync(stream, docSnapshot.MimeType, docSnapshot.ForceVisionOcr, ct))
                .ConfigureAwait(false);

            chunks = _chunker.Chunk(parsed);

            var preEmbedQuota = await _quotaService.CheckAvailableAsync(tenantId, ct).ConfigureAwait(false);
            if (!preEmbedQuota.IsAllowed)
            {
                throw new QuotaExceededException(
                    preEmbedQuota.BlockReason ?? "Doanh nghiệp đã đạt 100% hạn mức token AI hàng tháng.");
            }

            embeddedChunks = new List<(TextChunk, float[])>(chunks.Count);

            foreach (var chunk in chunks)
            {
                var vector = await _embeddingProvider.EmbedAsync(chunk.Content, ct).ConfigureAwait(false);
                embeddedChunks.Add((chunk, vector));
            }

            var totalEmbeddingTokens = chunks.Sum(c => Math.Max(1, c.TokenCount));
            if (totalEmbeddingTokens > 0)
            {
                await _quotaService.RecordUsageAsync(new AiUsageRecord(
                    tenantId,
                    null,
                    OperationType: "DocumentEmbedding",
                    ModelName: "text-embedding",
                    PromptTokens: 0,
                    CompletionTokens: 0,
                    EmbeddingTokens: totalEmbeddingTokens,
                    EstimatedCostUsd: 0m), ct).ConfigureAwait(false);
            }
        }
        catch (QuotaExceededException ex)
        {
            await MarkStatusAsync(tenantId, documentId, DocumentStatuses.PausedQuota, ex.Message, ct).ConfigureAwait(false);
            return;
        }
        catch (DocumentCorruptedOrEncryptedException)
        {
            await MarkStatusAsync(tenantId, documentId, DocumentStatuses.Failed, CorruptOrEncryptedVietnameseError, ct)
                .ConfigureAwait(false);
            return;
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or NotSupportedException)
        {
            await MarkStatusAsync(
                tenantId,
                documentId,
                DocumentStatuses.Failed,
                $"{CorruptOrEncryptedVietnameseError} ({ex.Message})",
                ct).ConfigureAwait(false);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            await MarkStatusAsync(
                tenantId,
                documentId,
                DocumentStatuses.Failed,
                TransientFailureVietnameseError,
                ct).ConfigureAwait(false);
            return;
        }

        var finishNow = _timeProvider.GetUtcNow();

        try
        {
            await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
            {
                var doc = await _db.Documents
                    .FirstOrDefaultAsync(d => d.Id == documentId && d.TenantId == tenantId && d.DeletedAt == null, token)
                    .ConfigureAwait(false);

                if (doc is null)
                {
                    return false;
                }

                var existingChunks = await _db.DocumentChunks
                    .Where(c => c.TenantId == tenantId && c.DocumentId == doc.Id)
                    .ToListAsync(token)
                    .ConfigureAwait(false);

                if (existingChunks.Count > 0)
                {
                    _db.DocumentChunks.RemoveRange(existingChunks);
                }

                foreach (var (chunk, vector) in embeddedChunks)
                {
                    _db.DocumentChunks.Add(new DocumentChunk
                    {
                        TenantId = tenantId,
                        DocumentId = doc.Id,
                        ChunkIndex = chunk.ChunkIndex,
                        PageNumber = chunk.PageNumber,
                        SectionTitle = chunk.SectionTitle?.Length > 500 ? chunk.SectionTitle[..500] : chunk.SectionTitle,
                        Content = chunk.Content,
                        TokenCount = chunk.TokenCount,
                        AccessLevel = doc.AccessLevel,
                        Embedding = new Vector(vector),
                        CreatedAt = finishNow,
                        UpdatedAt = finishNow
                    });
                }

                // Atomically flip previous versions in the same version_group_id to is_latest = false
                // ONLY when the new version reaches Ready.
                var previousLatestDocs = await _db.Documents
                    .Where(d => d.TenantId == tenantId &&
                                d.VersionGroupId == doc.VersionGroupId &&
                                d.Id != doc.Id &&
                                d.IsLatest)
                    .ToListAsync(token)
                    .ConfigureAwait(false);

                foreach (var prev in previousLatestDocs)
                {
                    prev.IsLatest = false;
                    prev.UpdatedAt = finishNow;
                    prev.Version++;
                }

                doc.IsLatest = true;
                doc.Status = DocumentStatuses.Ready;
                doc.PageCount = parsed.PageCount;
                doc.ChunkCount = embeddedChunks.Count;
                doc.IndexedAt = finishNow;
                doc.ErrorMessage = null;
                doc.UpdatedAt = finishNow;
                doc.Version++;

                await _db.SaveChangesAsync(token).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            await MarkStatusAsync(
                tenantId,
                documentId,
                DocumentStatuses.Failed,
                TransientFailureVietnameseError,
                ct).ConfigureAwait(false);
            return;
        }

        await _auditWriter.WriteAsync(new AuditEntry(
            tenantId,
            null,
            "System",
            "Document.Indexed",
            "Document",
            documentId.ToString("D"),
            PayloadAfterJson: JsonSerializer.Serialize(new
            {
                DocumentId = documentId,
                Status = DocumentStatuses.Ready,
                parsed.PageCount,
                ChunkCount = embeddedChunks.Count
            }),
            OccurredAt: finishNow), ct).ConfigureAwait(false);
    }

    private async Task MarkStatusAsync(
        Guid tenantId,
        Guid documentId,
        string status,
        string errorMessage,
        CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow();
        await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var doc = await _db.Documents
                .FirstOrDefaultAsync(d => d.Id == documentId && d.TenantId == tenantId && d.DeletedAt == null, token)
                .ConfigureAwait(false);

            if (doc is null)
            {
                return false;
            }

            doc.Status = status;
            doc.ErrorMessage = errorMessage.Length > 2000 ? errorMessage[..2000] : errorMessage;
            doc.UpdatedAt = now;
            doc.Version++;

            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    private async Task<T> RunInTenantContextAsync<T>(Guid tenantId, Func<Task<T>> action)
    {
        if (_tenantContext is not MutableTenantContext mutable)
        {
            return await action().ConfigureAwait(false);
        }

        var prevTenantId = mutable.TenantId;
        var prevUserId = mutable.UserId;
        var prevRole = mutable.WorkspaceRole;
        var prevAdmin = mutable.IsPlatformAdmin;

        mutable.SetContext(tenantId, prevUserId, prevRole, prevAdmin);
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            mutable.SetContext(prevTenantId, prevUserId, prevRole, prevAdmin);
        }
    }
}

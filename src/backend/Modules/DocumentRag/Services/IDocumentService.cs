using System.Security.Cryptography;
using System.Text.Json;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.DocumentRag.Contracts;
using SmeAssistant.Modules.DocumentRag.Domain;
using SmeAssistant.Modules.DocumentRag.Jobs;
using SmeAssistant.Modules.DocumentRag.Persistence;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.DocumentRag.Services;

public interface IDocumentService
{
    Task<Result<DocumentDto>> UploadAsync(
        Stream fileStream,
        string fileName,
        string? contentType,
        long fileSize,
        string? title,
        string? docType,
        string? accessLevel,
        bool forceVisionOcr,
        CancellationToken ct = default);

    Task<Result<DocumentDto>> UploadNewVersionAsync(
        Guid versionGroupId,
        Stream fileStream,
        string fileName,
        string? contentType,
        long fileSize,
        string? title,
        string? docType,
        string? accessLevel,
        bool forceVisionOcr,
        CancellationToken ct = default);

    Task<Result<IReadOnlyList<DocumentDto>>> ListDocumentsAsync(
        string? docType = null,
        string? status = null,
        bool includeAllVersions = false,
        CancellationToken ct = default);

    Task<Result<DocumentDto>> GetDocumentAsync(Guid documentId, CancellationToken ct = default);

    Task<Result<DocumentDownloadResult>> OpenDownloadStreamAsync(Guid documentId, CancellationToken ct = default);

    Task<Result<DocumentDto>> UpdateAccessLevelAsync(Guid documentId, string accessLevel, CancellationToken ct = default);

    Task<Result> SoftDeleteAsync(Guid documentId, CancellationToken ct = default);
}

public sealed class DocumentService : IDocumentService
{
    private readonly DocumentRagDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly IDocumentStorage _storage;
    private readonly IBackgroundJobClient _backgroundJobs;
    private readonly TimeProvider _timeProvider;
    private readonly IAuditWriter _auditWriter;

    public DocumentService(
        DocumentRagDbContext db,
        ITenantContext tenantContext,
        IDocumentStorage storage,
        IBackgroundJobClient backgroundJobs,
        TimeProvider timeProvider,
        IAuditWriter auditWriter)
    {
        _db = db;
        _tenantContext = tenantContext;
        _storage = storage;
        _backgroundJobs = backgroundJobs;
        _timeProvider = timeProvider;
        _auditWriter = auditWriter;
    }

    public async Task<Result<DocumentDto>> UploadAsync(
        Stream fileStream,
        string fileName,
        string? contentType,
        long fileSize,
        string? title,
        string? docType,
        string? accessLevel,
        bool forceVisionOcr,
        CancellationToken ct = default)
    {
        if (!TryGetTenant(out var tenantId, out var role))
        {
            return Result<DocumentDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!DocumentTypes.TryNormalize(docType ?? DocumentTypes.Other, out var normalizedDocType))
        {
            return Result<DocumentDto>.Failure(
                "INVALID_DOC_TYPE",
                "docType must be Contract, Invoice, Sop, Policy, or Other.");
        }

        if (!DocumentAccessLevels.TryNormalize(accessLevel ?? DocumentAccessLevels.PublicInternal, out var normalizedAccessLevel))
        {
            return Result<DocumentDto>.Failure(
                "INVALID_ACCESS_LEVEL",
                "accessLevel must be PublicInternal, Sales, Warehouse, Finance, or ExecutiveConfidential.");
        }

        if (!DocumentAccessLevels.CanRoleAccess(role, normalizedAccessLevel))
        {
            return Result<DocumentDto>.Failure(
                "ACCESS_LEVEL_FORBIDDEN",
                $"Role '{role}' is not permitted to upload a document with access level '{normalizedAccessLevel}'.");
        }

        var readResult = await ValidateAndBufferFileAsync(fileStream, fileName, contentType, fileSize, ct)
            .ConfigureAwait(false);
        if (readResult.IsFailure || readResult.Value is null)
        {
            return Result<DocumentDto>.Failure(readResult.ErrorCode!, readResult.ErrorMessage!);
        }

        var file = readResult.Value;
        var now = _timeProvider.GetUtcNow();
        var documentId = Guid.NewGuid();
        var versionGroupId = Guid.NewGuid();
        var storageKey = DocumentStorageKeyBuilder.Build(tenantId, documentId, file.SafeFileName);
        var resolvedTitle = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(file.SafeFileName) : title.Trim();
        if (resolvedTitle.Length > 255)
        {
            resolvedTitle = resolvedTitle[..255];
        }

        await using (var uploadStream = new MemoryStream(file.Bytes, writable: false))
        {
            await _storage.SaveAsync(storageKey, uploadStream, file.MimeType, ct).ConfigureAwait(false);
        }

        var doc = new Document
        {
            Id = documentId,
            TenantId = tenantId,
            VersionGroupId = versionGroupId,
            VersionNumber = 1,
            IsLatest = true,
            Title = resolvedTitle,
            FileName = file.SafeFileName,
            MimeType = file.MimeType,
            FileSizeBytes = file.Bytes.LongLength,
            Sha256Hash = file.Sha256Hex,
            StorageKey = storageKey,
            DocType = normalizedDocType,
            AccessLevel = normalizedAccessLevel,
            Status = DocumentStatuses.Pending,
            ForceVisionOcr = forceVisionOcr,
            UploadedBy = _tenantContext.UserId,
            Version = 1L,
            CreatedAt = now,
            UpdatedAt = now
        };

        try
        {
            await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
            {
                _db.Documents.Add(doc);
                await _db.SaveChangesAsync(token).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            await _storage.DeleteAsync(storageKey, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        _backgroundJobs.Enqueue<IndexDocumentJob>(job => job.ExecuteAsync(tenantId, doc.Id, CancellationToken.None));

        await WriteAuditAsync(
            tenantId,
            "Document.Uploaded",
            doc.Id,
            new { doc.Id, doc.VersionGroupId, doc.VersionNumber, doc.Title, doc.DocType, doc.AccessLevel, role },
            now,
            ct).ConfigureAwait(false);

        return Result<DocumentDto>.Success(MapDto(doc));
    }

    public async Task<Result<DocumentDto>> UploadNewVersionAsync(
        Guid versionGroupId,
        Stream fileStream,
        string fileName,
        string? contentType,
        long fileSize,
        string? title,
        string? docType,
        string? accessLevel,
        bool forceVisionOcr,
        CancellationToken ct = default)
    {
        if (!TryGetTenant(out var tenantId, out var role))
        {
            return Result<DocumentDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        var readResult = await ValidateAndBufferFileAsync(fileStream, fileName, contentType, fileSize, ct)
            .ConfigureAwait(false);
        if (readResult.IsFailure || readResult.Value is null)
        {
            return Result<DocumentDto>.Failure(readResult.ErrorCode!, readResult.ErrorMessage!);
        }

        string? normalizedDocType = null;
        if (!string.IsNullOrWhiteSpace(docType))
        {
            if (!DocumentTypes.TryNormalize(docType, out var dt))
            {
                return Result<DocumentDto>.Failure(
                    "INVALID_DOC_TYPE",
                    "docType must be Contract, Invoice, Sop, Policy, or Other.");
            }

            normalizedDocType = dt;
        }

        string? normalizedAccessLevel = null;
        if (!string.IsNullOrWhiteSpace(accessLevel))
        {
            if (!DocumentAccessLevels.TryNormalize(accessLevel, out var al))
            {
                return Result<DocumentDto>.Failure(
                    "INVALID_ACCESS_LEVEL",
                    "accessLevel must be PublicInternal, Sales, Warehouse, Finance, or ExecutiveConfidential.");
            }

            normalizedAccessLevel = al;
        }

        var existingVersions = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.Documents
                .AsNoTracking()
                .Where(d => d.TenantId == tenantId && d.VersionGroupId == versionGroupId)
                .OrderByDescending(d => d.VersionNumber)
                .ToListAsync(token), ct).ConfigureAwait(false);

        var activeReference = existingVersions.FirstOrDefault(d => d.DeletedAt == null);
        if (activeReference is null)
        {
            return Result<DocumentDto>.Failure("VERSION_GROUP_NOT_FOUND", "Document version group was not found.");
        }

        if (!DocumentAccessLevels.CanRoleAccess(role, activeReference.AccessLevel))
        {
            return Result<DocumentDto>.Failure(
                "DOCUMENT_ACCESS_DENIED",
                $"Role '{role}' is not permitted to upload a version for access level '{activeReference.AccessLevel}'.");
        }

        if (normalizedAccessLevel is not null &&
            !string.Equals(normalizedAccessLevel, activeReference.AccessLevel, StringComparison.Ordinal) &&
            !string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal))
        {
            return Result<DocumentDto>.Failure(
                "ACCESS_LEVEL_FORBIDDEN",
                "Only workspace Owner can change document access level when uploading a new version.");
        }

        var file = readResult.Value;
        var now = _timeProvider.GetUtcNow();
        var documentId = Guid.NewGuid();
        var nextVersionNumber = existingVersions[0].VersionNumber + 1;
        var storageKey = DocumentStorageKeyBuilder.Build(tenantId, documentId, file.SafeFileName);
        var resolvedTitle = string.IsNullOrWhiteSpace(title) ? activeReference.Title : title.Trim();
        if (resolvedTitle.Length > 255)
        {
            resolvedTitle = resolvedTitle[..255];
        }

        await using (var uploadStream = new MemoryStream(file.Bytes, writable: false))
        {
            await _storage.SaveAsync(storageKey, uploadStream, file.MimeType, ct).ConfigureAwait(false);
        }

        var doc = new Document
        {
            Id = documentId,
            TenantId = tenantId,
            VersionGroupId = versionGroupId,
            VersionNumber = nextVersionNumber,
            IsLatest = false,
            Title = resolvedTitle,
            FileName = file.SafeFileName,
            MimeType = file.MimeType,
            FileSizeBytes = file.Bytes.LongLength,
            Sha256Hash = file.Sha256Hex,
            StorageKey = storageKey,
            DocType = normalizedDocType ?? activeReference.DocType,
            AccessLevel = normalizedAccessLevel ?? activeReference.AccessLevel,
            Status = DocumentStatuses.Pending,
            ForceVisionOcr = forceVisionOcr,
            UploadedBy = _tenantContext.UserId,
            Version = 1L,
            CreatedAt = now,
            UpdatedAt = now
        };

        try
        {
            await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
            {
                _db.Documents.Add(doc);
                await _db.SaveChangesAsync(token).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            await _storage.DeleteAsync(storageKey, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        _backgroundJobs.Enqueue<IndexDocumentJob>(job => job.ExecuteAsync(tenantId, doc.Id, CancellationToken.None));

        await WriteAuditAsync(
            tenantId,
            "Document.VersionUploaded",
            doc.Id,
            new { doc.Id, doc.VersionGroupId, doc.VersionNumber, doc.Title, doc.DocType, doc.AccessLevel },
            now,
            ct).ConfigureAwait(false);

        return Result<DocumentDto>.Success(MapDto(doc));
    }

    public async Task<Result<IReadOnlyList<DocumentDto>>> ListDocumentsAsync(
        string? docType = null,
        string? status = null,
        bool includeAllVersions = false,
        CancellationToken ct = default)
    {
        if (!TryGetTenant(out var tenantId, out var role))
        {
            return Result<IReadOnlyList<DocumentDto>>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        var allowedLevels = DocumentAccessLevels.GetAllowedLevelsForRole(role);
        if (allowedLevels.Count == 0)
        {
            return Result<IReadOnlyList<DocumentDto>>.Success(Array.Empty<DocumentDto>());
        }

        string? normalizedDocType = null;
        if (!string.IsNullOrWhiteSpace(docType))
        {
            if (!DocumentTypes.TryNormalize(docType, out var dt))
            {
                return Result<IReadOnlyList<DocumentDto>>.Failure("INVALID_DOC_TYPE", "Invalid docType filter.");
            }

            normalizedDocType = dt;
        }

        var docs = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
        {
            var query = _db.Documents
                .AsNoTracking()
                .Where(d => d.TenantId == tenantId && d.DeletedAt == null && allowedLevels.Contains(d.AccessLevel));

            if (!includeAllVersions)
            {
                query = query.Where(d => d.IsLatest);
            }

            if (normalizedDocType is not null)
            {
                query = query.Where(d => d.DocType == normalizedDocType);
            }

            if (!string.IsNullOrWhiteSpace(status))
            {
                var trimmedStatus = status.Trim();
                query = query.Where(d => d.Status == trimmedStatus);
            }

            return query
                .OrderByDescending(d => d.CreatedAt)
                .ThenByDescending(d => d.VersionNumber)
                .ToListAsync(token);
        }, ct).ConfigureAwait(false);

        IReadOnlyList<DocumentDto> dtos = docs.Select(MapDto).ToList();
        return Result<IReadOnlyList<DocumentDto>>.Success(dtos);
    }

    public async Task<Result<DocumentDto>> GetDocumentAsync(Guid documentId, CancellationToken ct = default)
    {
        if (!TryGetTenant(out var tenantId, out var role))
        {
            return Result<DocumentDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        var doc = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.Documents
                .AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == documentId && d.TenantId == tenantId && d.DeletedAt == null, token),
            ct).ConfigureAwait(false);

        if (doc is null)
        {
            return Result<DocumentDto>.Failure("DOCUMENT_NOT_FOUND", "Document was not found.");
        }

        if (!DocumentAccessLevels.CanRoleAccess(role, doc.AccessLevel))
        {
            return Result<DocumentDto>.Failure("DOCUMENT_ACCESS_DENIED", "You do not have access to this document.");
        }

        return Result<DocumentDto>.Success(MapDto(doc));
    }

    public async Task<Result<DocumentDownloadResult>> OpenDownloadStreamAsync(Guid documentId, CancellationToken ct = default)
    {
        if (!TryGetTenant(out var tenantId, out var role))
        {
            return Result<DocumentDownloadResult>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        var doc = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.Documents
                .AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == documentId && d.TenantId == tenantId && d.DeletedAt == null, token),
            ct).ConfigureAwait(false);

        if (doc is null)
        {
            return Result<DocumentDownloadResult>.Failure("DOCUMENT_NOT_FOUND", "Document was not found.");
        }

        if (!DocumentAccessLevels.CanRoleAccess(role, doc.AccessLevel))
        {
            return Result<DocumentDownloadResult>.Failure("DOCUMENT_ACCESS_DENIED", "You do not have access to download this document.");
        }

        var stream = await _storage.OpenReadAsync(doc.StorageKey, ct).ConfigureAwait(false);
        return Result<DocumentDownloadResult>.Success(new DocumentDownloadResult(stream, doc.FileName, doc.MimeType));
    }

    public async Task<Result<DocumentDto>> UpdateAccessLevelAsync(Guid documentId, string accessLevel, CancellationToken ct = default)
    {
        if (!TryGetTenant(out var tenantId, out var role))
        {
            return Result<DocumentDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal))
        {
            return Result<DocumentDto>.Failure("FORBIDDEN_ROLE", "Only workspace Owner can update document access level.");
        }

        if (!DocumentAccessLevels.TryNormalize(accessLevel, out var normalizedAccessLevel))
        {
            return Result<DocumentDto>.Failure(
                "INVALID_ACCESS_LEVEL",
                "accessLevel must be PublicInternal, Sales, Warehouse, Finance, or ExecutiveConfidential.");
        }

        var now = _timeProvider.GetUtcNow();
        string? previousAccessLevel = null;
        var result = await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var doc = await _db.Documents
                .FirstOrDefaultAsync(d => d.Id == documentId && d.TenantId == tenantId && d.DeletedAt == null, token)
                .ConfigureAwait(false);

            if (doc is null)
            {
                return Result<DocumentDto>.Failure("DOCUMENT_NOT_FOUND", "Document was not found.");
            }

            previousAccessLevel = doc.AccessLevel;
            doc.AccessLevel = normalizedAccessLevel;
            doc.UpdatedAt = now;
            doc.Version++;

            var chunks = await _db.DocumentChunks
                .Where(c => c.TenantId == tenantId && c.DocumentId == doc.Id)
                .ToListAsync(token)
                .ConfigureAwait(false);

            foreach (var chunk in chunks)
            {
                chunk.AccessLevel = normalizedAccessLevel;
                chunk.UpdatedAt = now;
            }

            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return Result<DocumentDto>.Success(MapDto(doc));
        }, ct).ConfigureAwait(false);

        if (result.IsSuccess && result.Value is not null)
        {
            await WriteAuditAsync(
                tenantId,
                "Document.AccessLevelUpdated",
                result.Value.Id,
                new { result.Value.Id, PreviousAccessLevel = previousAccessLevel, result.Value.AccessLevel },
                now,
                ct).ConfigureAwait(false);
        }

        return result;
    }

    public async Task<Result> SoftDeleteAsync(Guid documentId, CancellationToken ct = default)
    {
        if (!TryGetTenant(out var tenantId, out var role))
        {
            return Result.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        var now = _timeProvider.GetUtcNow();
        var result = await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var doc = await _db.Documents
                .FirstOrDefaultAsync(d => d.Id == documentId && d.TenantId == tenantId && d.DeletedAt == null, token)
                .ConfigureAwait(false);

            if (doc is null)
            {
                return Result.Failure("DOCUMENT_NOT_FOUND", "Document was not found.");
            }

            if (!DocumentAccessLevels.CanRoleAccess(role, doc.AccessLevel))
            {
                return Result.Failure("DOCUMENT_ACCESS_DENIED", "You do not have access to delete this document.");
            }

            var wasLatest = doc.IsLatest;
            doc.DeletedAt = now;
            doc.IsLatest = false;
            doc.UpdatedAt = now;
            doc.Version++;

            if (wasLatest)
            {
                var fallbackLatest = await _db.Documents
                    .Where(d => d.TenantId == tenantId &&
                                d.VersionGroupId == doc.VersionGroupId &&
                                d.Id != doc.Id &&
                                d.DeletedAt == null &&
                                d.Status == DocumentStatuses.Ready)
                    .OrderByDescending(d => d.VersionNumber)
                    .FirstOrDefaultAsync(token)
                    .ConfigureAwait(false);

                if (fallbackLatest is not null)
                {
                    fallbackLatest.IsLatest = true;
                    fallbackLatest.UpdatedAt = now;
                    fallbackLatest.Version++;
                }
            }

            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return Result.Success();
        }, ct).ConfigureAwait(false);

        if (result.IsSuccess)
        {
            await WriteAuditAsync(
                tenantId,
                "Document.SoftDeleted",
                documentId,
                new { DocumentId = documentId, DeletedAt = now },
                now,
                ct).ConfigureAwait(false);
        }

        return result;
    }

    internal static DocumentDto MapDto(Document doc)
        => new(
            doc.Id,
            doc.VersionGroupId,
            doc.VersionNumber,
            doc.IsLatest,
            doc.Title,
            doc.FileName,
            doc.MimeType,
            doc.FileSizeBytes,
            doc.Sha256Hash,
            doc.DocType,
            doc.AccessLevel,
            doc.Status,
            doc.ForceVisionOcr,
            doc.ErrorMessage,
            doc.PageCount,
            doc.ChunkCount,
            doc.UploadedBy,
            doc.CreatedAt,
            doc.UpdatedAt,
            doc.IndexedAt);

    private bool TryGetTenant(out Guid tenantId, out string role)
    {
        if (_tenantContext.TenantId.HasValue && !string.IsNullOrWhiteSpace(_tenantContext.WorkspaceRole))
        {
            tenantId = _tenantContext.TenantId.Value;
            role = _tenantContext.WorkspaceRole;
            return true;
        }

        tenantId = Guid.Empty;
        role = string.Empty;
        return false;
    }

    private Task WriteAuditAsync(
        Guid tenantId,
        string action,
        Guid entityId,
        object payloadAfter,
        DateTimeOffset occurredAt,
        CancellationToken ct)
        => _auditWriter.WriteAsync(new AuditEntry(
            tenantId,
            _tenantContext.UserId,
            "Human",
            action,
            "Document",
            entityId.ToString("D"),
            PayloadAfterJson: JsonSerializer.Serialize(payloadAfter),
            OccurredAt: occurredAt), ct);

    private sealed record BufferedUpload(byte[] Bytes, string SafeFileName, string MimeType, string Sha256Hex);

    private static async Task<Result<BufferedUpload>> ValidateAndBufferFileAsync(
        Stream fileStream,
        string fileName,
        string? contentType,
        long fileSize,
        CancellationToken ct)
    {
        if (fileStream is null || string.IsNullOrWhiteSpace(fileName))
        {
            return Result<BufferedUpload>.Failure("EMPTY_DOCUMENT_FILE", "Document file is required.");
        }

        if (fileSize > DocumentUploadLimits.MaxFileSizeBytes)
        {
            return Result<BufferedUpload>.Failure(
                "FILE_TOO_LARGE",
                "File size exceeds the 25MB maximum limit.");
        }

        var safeFileName = Path.GetFileName(fileName.Trim());
        if (!DocumentUploadLimits.TryResolveAllowedMimeType(safeFileName, contentType, out var mimeType))
        {
            return Result<BufferedUpload>.Failure(
                "INVALID_DOCUMENT_FORMAT",
                "Only .pdf (application/pdf) and .docx files are allowed.");
        }

        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        long totalRead = 0;
        int bytesRead;
        while ((bytesRead = await fileStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            totalRead += bytesRead;
            if (totalRead > DocumentUploadLimits.MaxFileSizeBytes)
            {
                return Result<BufferedUpload>.Failure(
                    "FILE_TOO_LARGE",
                    "File size exceeds the 25MB maximum limit.");
            }

            await ms.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
        }

        if (totalRead == 0)
        {
            return Result<BufferedUpload>.Failure("EMPTY_DOCUMENT_FILE", "Uploaded document cannot be empty.");
        }

        var bytes = ms.ToArray();
        var hashHex = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return Result<BufferedUpload>.Success(new BufferedUpload(bytes, safeFileName, mimeType, hashHex));
    }
}

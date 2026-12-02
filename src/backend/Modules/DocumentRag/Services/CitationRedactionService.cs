using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.DocumentRag.Contracts;
using SmeAssistant.Modules.DocumentRag.Domain;
using SmeAssistant.Modules.DocumentRag.Persistence;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.DocumentRag.Services;

public interface ICitationRedactionService
{
    Task<IReadOnlyList<CitationDto>> RedactStaleCitationsAsync(
        IReadOnlyList<CitationDto> storedCitations,
        string viewerRole,
        CancellationToken ct = default);
}

public sealed class CitationRedactionService : ICitationRedactionService
{
    public const string RedactedExcerptMessage = "[Tài liệu đã bị xóa hoặc bạn không còn quyền truy cập]";
    public const string RedactedFileName = "[Đã ẩn]";

    private readonly DocumentRagDbContext _db;
    private readonly ITenantContext _tenantContext;

    public CitationRedactionService(DocumentRagDbContext db, ITenantContext tenantContext)
    {
        _db = db;
        _tenantContext = tenantContext;
    }

    public async Task<IReadOnlyList<CitationDto>> RedactStaleCitationsAsync(
        IReadOnlyList<CitationDto> storedCitations,
        string viewerRole,
        CancellationToken ct = default)
    {
        if (storedCitations is null || storedCitations.Count == 0)
        {
            return Array.Empty<CitationDto>();
        }

        if (!_tenantContext.TenantId.HasValue)
        {
            return storedCitations.Select(Redact).ToList();
        }

        var tenantId = _tenantContext.TenantId.Value;
        var documentIds = storedCitations
            .Select(c => c.DocumentId)
            .Distinct()
            .ToList();

        var liveDocuments = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.Documents
                .AsNoTracking()
                .Where(d => d.TenantId == tenantId && documentIds.Contains(d.Id))
                .Select(d => new LiveDocumentAclState(d.Id, d.TenantId, d.AccessLevel, d.DeletedAt))
                .ToListAsync(token),
            ct).ConfigureAwait(false);

        var docsById = liveDocuments.ToDictionary(d => d.Id);
        var result = new List<CitationDto>(storedCitations.Count);

        foreach (var citation in storedCitations)
        {
            if (!docsById.TryGetValue(citation.DocumentId, out var liveDoc) ||
                liveDoc.TenantId != tenantId ||
                liveDoc.DeletedAt is not null ||
                !DocumentAccessLevels.CanRoleAccess(viewerRole, liveDoc.AccessLevel))
            {
                result.Add(Redact(citation));
            }
            else
            {
                result.Add(citation with { IsRedacted = false });
            }
        }

        return result;
    }

    private static CitationDto Redact(CitationDto citation)
        => citation with
        {
            FileName = RedactedFileName,
            SectionTitle = null,
            Excerpt = RedactedExcerptMessage,
            DownloadUrl = null,
            IsRedacted = true
        };

    private sealed record LiveDocumentAclState(
        Guid Id,
        Guid TenantId,
        string AccessLevel,
        DateTimeOffset? DeletedAt);
}

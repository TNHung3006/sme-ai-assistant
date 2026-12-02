using Pgvector;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.DocumentRag.Domain;

public sealed class DocumentChunk : TenantScopedEntity
{
    public Guid DocumentId { get; set; }
    public int ChunkIndex { get; set; }
    public int? PageNumber { get; set; }
    public string? SectionTitle { get; set; }
    public string Content { get; set; } = string.Empty;
    public int TokenCount { get; set; }
    public string AccessLevel { get; set; } = DocumentAccessLevels.PublicInternal;
    public Vector? Embedding { get; set; }

    public Document? Document { get; set; }
}

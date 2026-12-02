using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.DocumentRag.Domain;

public sealed class Document : TenantScopedEntity
{
    public Guid VersionGroupId { get; set; }
    public int VersionNumber { get; set; } = 1;
    public bool IsLatest { get; set; }
    public string Title { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string MimeType { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public string Sha256Hash { get; set; } = string.Empty;
    public string StorageKey { get; set; } = string.Empty;
    public string DocType { get; set; } = DocumentTypes.Other;
    public string AccessLevel { get; set; } = DocumentAccessLevels.PublicInternal;
    public string Status { get; set; } = DocumentStatuses.Pending;
    public bool ForceVisionOcr { get; set; }
    public string? ErrorMessage { get; set; }
    public int PageCount { get; set; }
    public int ChunkCount { get; set; }
    public Guid? UploadedBy { get; set; }
    public DateTimeOffset? IndexedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public long Version { get; set; } = 1L;

    public ICollection<DocumentChunk> Chunks { get; set; } = new List<DocumentChunk>();
}

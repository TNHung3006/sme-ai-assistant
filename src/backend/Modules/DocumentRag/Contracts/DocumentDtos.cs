namespace SmeAssistant.Modules.DocumentRag.Contracts;

public sealed record DocumentDto(
    Guid Id,
    Guid VersionGroupId,
    int VersionNumber,
    bool IsLatest,
    string Title,
    string FileName,
    string MimeType,
    long FileSizeBytes,
    string Sha256Hash,
    string DocType,
    string AccessLevel,
    string Status,
    bool ForceVisionOcr,
    string? ErrorMessage,
    int PageCount,
    int ChunkCount,
    Guid? UploadedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? IndexedAt);

public sealed record DocumentDownloadResult(
    Stream Content,
    string FileName,
    string MimeType);

public sealed record UpdateAccessLevelRequest(string AccessLevel);

public sealed record ParsedSection(
    int? PageNumber,
    string? SectionTitle,
    string Content,
    bool UsedVisionOcr = false);

public sealed record ParsedDocument(
    int PageCount,
    IReadOnlyList<ParsedSection> Sections);

public sealed record TextChunk(
    int ChunkIndex,
    int? PageNumber,
    string? SectionTitle,
    string Content,
    int TokenCount);

public sealed class QuotaExceededException : Exception
{
    public QuotaExceededException(string message)
        : base(message)
    {
    }
}

public sealed class DocumentCorruptedOrEncryptedException : Exception
{
    public DocumentCorruptedOrEncryptedException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

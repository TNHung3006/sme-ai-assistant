namespace SmeAssistant.Modules.DocumentRag.Contracts;

public sealed record RagSearchRequest(
    string Query,
    int TopK = 6,
    double MinScore = 0.01);

public sealed record RagChunkHit(
    Guid DocumentId,
    string FileName,
    string Title,
    int PageNumber,
    string? SectionTitle,
    string Excerpt,
    double RrfScore,
    double VectorScore,
    double KeywordScore);

public sealed record CitationDto(
    Guid DocumentId,
    string FileName,
    int PageNumber,
    string? SectionTitle,
    string Excerpt,
    string? DownloadUrl,
    bool IsRedacted = false);

public sealed record ContractMetadataSuggestion(
    Guid DocumentId,
    string? ContractNo,
    string? Title,
    string? CounterpartyName,
    string? CounterpartyEmail,
    DateOnly? StartDate,
    DateOnly? EndDate,
    decimal? ContractValue);

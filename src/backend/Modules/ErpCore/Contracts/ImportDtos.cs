namespace SmeAssistant.Modules.ErpCore.Contracts;

public sealed record ImportTargetFieldDto(
    string Key,
    string Label,
    bool Required);

public sealed record ImportRowErrorDto(
    int RowNumber,
    string? Field,
    string Code,
    string Message);

public sealed record ImportPreviewDto(
    Guid JobId,
    string EntityType,
    string FileName,
    string Status,
    IReadOnlyList<string> DetectedHeaders,
    IReadOnlyList<ImportTargetFieldDto> AvailableTargetFields,
    Dictionary<string, string> SuggestedMapping,
    int TotalRows,
    int ValidRows,
    int InvalidRows,
    IReadOnlyList<Dictionary<string, string>> SampleRows,
    IReadOnlyList<ImportRowErrorDto> Errors,
    DateTimeOffset CreatedAt);

public sealed record ConfirmImportRequest(
    Dictionary<string, string>? ColumnMapping = null);

public sealed record ImportJobDto(
    Guid Id,
    Guid TenantId,
    string EntityType,
    string FileName,
    string Status,
    Dictionary<string, string> ColumnMapping,
    int TotalRows,
    int InsertedRows,
    int UpdatedRows,
    int FailedRows,
    IReadOnlyList<ImportRowErrorDto> Errors,
    Guid? CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

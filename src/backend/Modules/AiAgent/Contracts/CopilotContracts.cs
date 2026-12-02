using SmeAssistant.Modules.DocumentRag.Contracts;

namespace SmeAssistant.Modules.AiAgent.Contracts;

public static class AgentStreamEventTypes
{
    public const string Status = "status";
    public const string Token = "token";
    public const string Citations = "citations";
    public const string TableAndSql = "table_and_sql";
    public const string Chart = "chart";
    public const string Proposal = "proposal";
    public const string Done = "done";
    public const string Error = "error";
}

public sealed record CreateChatSessionRequest(string? Title = null);

public sealed record SendChatMessageRequest(string? Message = null, string? Prompt = null)
{
    public string ResolvePrompt()
        => !string.IsNullOrWhiteSpace(Message) ? Message : (Prompt ?? string.Empty);
}

public sealed record ChatSessionDto(
    Guid Id,
    string Title,
    DateTimeOffset LastMessageAt,
    DateTimeOffset CreatedAt);

public sealed record ChatMessageDto(
    Guid Id,
    Guid SessionId,
    string Role,
    string Content,
    IReadOnlyList<CitationDto> Citations,
    TableAndSqlPayload? TableAndSql,
    ChartSpecPayload? ChartSpec,
    ProposalPayload? Proposal,
    int ToolCallsCount,
    DateTimeOffset CreatedAt);

public sealed record TableAndSqlPayload(
    string Sql,
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows,
    int RowCount,
    bool WasTruncated,
    long LatencyMs);

public sealed record ChartSeriesItem(
    string Name,
    IReadOnlyList<double> Data);

public sealed record ChartSpecPayload(
    string ChartType,
    string Title,
    IReadOnlyList<string> XAxis,
    IReadOnlyList<ChartSeriesItem> Series,
    string? UnitFormat = null);

public sealed record ProposalPayload(
    Guid ProposalId,
    string ActionType,
    string Title,
    string Summary,
    string Status);

public sealed record AgentStatusPayload(string Message);

public sealed record AgentTokenPayload(string Text);

public sealed record AgentCitationsPayload(IReadOnlyList<CitationDto> Citations);

public sealed record AgentDonePayload(Guid SessionId, Guid MessageId);

public sealed record AgentErrorPayload(string Code, string Message);

public sealed record AgentStreamEvent(string EventType, object Payload);

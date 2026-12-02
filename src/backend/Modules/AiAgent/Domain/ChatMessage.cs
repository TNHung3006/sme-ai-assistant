using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.AiAgent.Domain;

public static class ChatMessageRoles
{
    public const string User = "user";
    public const string Assistant = "assistant";
}

/// <summary>
/// Persisted user or assistant turn in a Copilot chat session, including structured tool payloads.
/// </summary>
public sealed class ChatMessage : TenantScopedEntity
{
    public Guid SessionId { get; set; }
    public string Role { get; set; } = ChatMessageRoles.User;
    public string Content { get; set; } = string.Empty;
    public string? CitationsJson { get; set; }
    public string? TableAndSqlJson { get; set; }
    public string? ChartSpecJson { get; set; }
    public string? ProposalJson { get; set; }
    public int ToolCallsCount { get; set; }
    public ChatSession? Session { get; set; }
}

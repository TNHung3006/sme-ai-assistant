using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.AiAgent.Domain;

/// <summary>
/// Persisted Copilot conversation session scoped to both tenant and user.
/// </summary>
public sealed class ChatSession : TenantScopedEntity
{
    public Guid UserId { get; set; }
    public string Title { get; set; } = string.Empty;
    public DateTimeOffset LastMessageAt { get; set; }
    public ICollection<ChatMessage> Messages { get; set; } = new List<ChatMessage>();
}

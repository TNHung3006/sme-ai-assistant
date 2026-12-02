using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.AiAgent.Domain;

/// <summary>
/// Tenant-scoped ledger of AI token consumption and estimated USD cost across Chat, Vision OCR, Embedding, and Polish Draft.
/// </summary>
public sealed class AiUsageLog : TenantScopedEntity
{
    public Guid? UserId { get; set; }
    public string OperationType { get; set; } = string.Empty;
    public string ModelName { get; set; } = string.Empty;
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public int EmbeddingTokens { get; set; }
    public int TotalTokens { get; set; }
    public decimal EstimatedCostUsd { get; set; }
    public string UsageMonth { get; set; } = string.Empty;
}

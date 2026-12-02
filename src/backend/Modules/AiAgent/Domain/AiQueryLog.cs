using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.AiAgent.Domain;

public static class AiQueryLogStatuses
{
    public const string Succeeded = "Succeeded";
    public const string GuardrailBlocked = "GuardrailBlocked";
    public const string ExecutionFailed = "ExecutionFailed";
}

/// <summary>
/// Audit log entry for every Text-to-SQL attempt (both permitted and guardrail-blocked).
/// </summary>
public sealed class AiQueryLog : TenantScopedEntity
{
    public Guid? UserId { get; set; }
    public string WorkspaceRole { get; set; } = string.Empty;
    public string DbRole { get; set; } = string.Empty;
    public string NaturalQuestion { get; set; } = string.Empty;
    public string GeneratedSql { get; set; } = string.Empty;
    public string? ExecutedSql { get; set; }
    public string Status { get; set; } = AiQueryLogStatuses.Succeeded;
    public string? ErrorMessage { get; set; }
    public int RowCount { get; set; }
    public long LatencyMs { get; set; }
}

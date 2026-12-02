using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.AnomalyAutomation.Domain;

public static class AuditActorTypes
{
    public const string Human = "Human";
    public const string AiSystem = "AiSystem";
    public const string PlatformAdmin = "PlatformAdmin";
    public const string System = "System";
    public const string ApiSync = "ApiSync";
}

/// <summary>
/// Immutable append-only audit trail record. Updates and deletes are blocked at both
/// the EF Core DbContext layer and the PostgreSQL RLS/trigger layer.
/// </summary>
public sealed class AuditLog : TenantScopedEntity
{
    public Guid? ActorUserId { get; set; }
    public string ActorType { get; set; } = AuditActorTypes.Human;
    public string Action { get; set; } = string.Empty;
    public string EntityType { get; set; } = string.Empty;
    public string? EntityId { get; set; }
    public string? PayloadBeforeJson { get; set; }
    public string? PayloadAfterJson { get; set; }
    public string? IpAddress { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}

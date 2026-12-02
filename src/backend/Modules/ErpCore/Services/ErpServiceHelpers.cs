using System.Text.Json;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Services;

internal static class ErpServiceHelpers
{
    public static bool TryGetTenant(ITenantContext tenantContext, out Guid tenantId, out string role)
    {
        if (tenantContext.TenantId.HasValue && !string.IsNullOrWhiteSpace(tenantContext.WorkspaceRole))
        {
            tenantId = tenantContext.TenantId.Value;
            role = tenantContext.WorkspaceRole;
            return true;
        }

        tenantId = Guid.Empty;
        role = string.Empty;
        return false;
    }

    public static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static bool IsAnyRole(string role, params string[] allowedRoles)
        => allowedRoles.Any(allowed => string.Equals(role, allowed, StringComparison.Ordinal));

    public static Task WriteAuditAsync(
        IAuditWriter auditWriter,
        Guid tenantId,
        Guid? actorUserId,
        string action,
        string entityType,
        Guid entityId,
        object? payloadAfter,
        DateTimeOffset occurredAt,
        CancellationToken ct)
    {
        var afterJson = payloadAfter is null ? null : JsonSerializer.Serialize(payloadAfter);
        return auditWriter.WriteAsync(new AuditEntry(
            tenantId,
            actorUserId,
            "Human",
            action,
            entityType,
            entityId.ToString("D"),
            PayloadAfterJson: afterJson,
            OccurredAt: occurredAt), ct);
    }
}

using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.AnomalyAutomation.Services;

/// <summary>
/// Real implementation of <see cref="IAnomalyQueryService"/> consumed by AI Copilot's
/// GetActiveAnomaliesPlugin and Dashboard summary, enforcing tenant and role visibility.
/// </summary>
public sealed class AnomalyQueryService : IAnomalyQueryService
{
    private readonly AnomalyAutomationDbContext _db;

    public AnomalyQueryService(AnomalyAutomationDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        _db = db;
    }

    public async Task<IReadOnlyList<ActiveAnomalySummary>> GetActiveAnomaliesAsync(
        Guid tenantId,
        string role,
        CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || string.IsNullOrWhiteSpace(role))
        {
            return [];
        }

        var rows = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.Anomalies
                .AsNoTracking()
                .Where(a => a.TenantId == tenantId
                    && (a.Status == AnomalyStatuses.Open || a.Status == AnomalyStatuses.Acknowledged))
                .OrderByDescending(a => a.DetectedAt)
                .ToListAsync(token), ct).ConfigureAwait(false);

        return rows
            .Where(a => IsVisibleToRole(a.VisibleRoles, role))
            .OrderByDescending(a => AnomalySeverity.Rank(a.Severity))
            .ThenByDescending(a => a.DetectedAt)
            .Select(a => new ActiveAnomalySummary(
                a.Id,
                a.RuleCode,
                a.Severity,
                a.Title,
                a.Description,
                a.Status,
                a.DetectedAt,
                a.SuggestedActionType))
            .ToList();
    }

    internal static bool IsVisibleToRole(string? visibleRolesCsv, string callerRole)
    {
        if (string.Equals(callerRole, WorkspaceRoles.Owner, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(visibleRolesCsv))
        {
            return false;
        }

        var roles = visibleRolesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return roles.Any(r => string.Equals(r, callerRole, StringComparison.OrdinalIgnoreCase));
    }
}

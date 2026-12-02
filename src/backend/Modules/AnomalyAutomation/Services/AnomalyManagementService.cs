using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.AnomalyAutomation.Contracts;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.AnomalyAutomation.Scanners;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.AnomalyAutomation.Services;

public interface IAnomalyManagementService
{
    Task<Result<IReadOnlyList<AnomalyDto>>> ListAnomaliesAsync(AnomalyListFilter? filter = null, CancellationToken ct = default);
    Task<Result<AnomalyDto>> AcknowledgeAsync(Guid anomalyId, CancellationToken ct = default);
    Task<Result<AnomalyDto>> ResolveAsync(Guid anomalyId, CancellationToken ct = default);
    Task<Result<AnomalyDto>> SnoozeAsync(Guid anomalyId, int days = 7, CancellationToken ct = default);
    Task<Result<IReadOnlyList<TenantAlertRuleDto>>> ListRulesAsync(CancellationToken ct = default);
    Task<Result<TenantAlertRuleDto>> UpdateRuleAsync(string ruleType, UpdateAlertRuleRequest request, CancellationToken ct = default);
}

public sealed class AnomalyManagementService : IAnomalyManagementService
{
    private readonly AnomalyAutomationDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly TimeProvider _timeProvider;
    private readonly IAuditWriter _auditWriter;

    public AnomalyManagementService(
        AnomalyAutomationDbContext db,
        ITenantContext tenantContext,
        TimeProvider timeProvider,
        IAuditWriter auditWriter)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(tenantContext);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(auditWriter);

        _db = db;
        _tenantContext = tenantContext;
        _timeProvider = timeProvider;
        _auditWriter = auditWriter;
    }

    public async Task<Result<IReadOnlyList<AnomalyDto>>> ListAnomaliesAsync(
        AnomalyListFilter? filter = null,
        CancellationToken ct = default)
    {
        if (!TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<IReadOnlyList<AnomalyDto>>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        var effectiveFilter = filter ?? new AnomalyListFilter();

        var rows = await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var query = _db.Anomalies
                .AsNoTracking()
                .Where(a => a.TenantId == tenantId);

            if (!string.IsNullOrWhiteSpace(effectiveFilter.Status))
            {
                var status = effectiveFilter.Status.Trim();
                query = query.Where(a => a.Status == status);
            }

            if (!string.IsNullOrWhiteSpace(effectiveFilter.Severity))
            {
                var severity = effectiveFilter.Severity.Trim();
                query = query.Where(a => a.Severity == severity);
            }

            if (!string.IsNullOrWhiteSpace(effectiveFilter.RuleCode))
            {
                var ruleCode = effectiveFilter.RuleCode.Trim();
                query = query.Where(a => a.RuleCode == ruleCode);
            }

            return await query
                .OrderByDescending(a => a.DetectedAt)
                .ToListAsync(token)
                .ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        var visible = rows
            .Where(a => AnomalyQueryService.IsVisibleToRole(a.VisibleRoles, role))
            .OrderByDescending(a => AnomalySeverity.Rank(a.Severity))
            .ThenByDescending(a => a.DetectedAt)
            .Select(a => MapAnomaly(a, role))
            .ToList();

        return Result<IReadOnlyList<AnomalyDto>>.Success(visible);
    }

    public Task<Result<AnomalyDto>> AcknowledgeAsync(Guid anomalyId, CancellationToken ct = default)
        => TransitionAnomalyAsync(anomalyId, AnomalyStatuses.Acknowledged, snoozeDays: null, ct);

    public Task<Result<AnomalyDto>> ResolveAsync(Guid anomalyId, CancellationToken ct = default)
        => TransitionAnomalyAsync(anomalyId, AnomalyStatuses.Resolved, snoozeDays: null, ct);

    public Task<Result<AnomalyDto>> SnoozeAsync(Guid anomalyId, int days = 7, CancellationToken ct = default)
    {
        if (days is < 1 or > 90)
        {
            return Task.FromResult(Result<AnomalyDto>.Failure("INVALID_SNOOZE_DAYS", "Snooze duration must be between 1 and 90 days."));
        }

        return TransitionAnomalyAsync(anomalyId, AnomalyStatuses.Snoozed, snoozeDays: days, ct);
    }

    public async Task<Result<IReadOnlyList<TenantAlertRuleDto>>> ListRulesAsync(CancellationToken ct = default)
    {
        if (!TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<IReadOnlyList<TenantAlertRuleDto>>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        var now = _timeProvider.GetUtcNow();
        var existing = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.TenantAlertRules
                .AsNoTracking()
                .Where(r => r.TenantId == tenantId)
                .OrderBy(r => r.RuleType)
                .ToListAsync(token), ct).ConfigureAwait(false);

        var byType = existing.ToDictionary(r => r.RuleType, StringComparer.OrdinalIgnoreCase);
        var defaults = AlertRuleDefaults.BuildDefaults(tenantId, now);

        var merged = defaults
            .Select(d => byType.TryGetValue(d.RuleType, out var saved) ? saved : d)
            .Where(r => AnomalyQueryService.IsVisibleToRole(r.VisibleRoles, role))
            .Select(MapRule)
            .ToList();

        return Result<IReadOnlyList<TenantAlertRuleDto>>.Success(merged);
    }

    public async Task<Result<TenantAlertRuleDto>> UpdateRuleAsync(
        string ruleType,
        UpdateAlertRuleRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<TenantAlertRuleDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal))
        {
            return Result<TenantAlertRuleDto>.Failure("FORBIDDEN_ROLE", "Only Owner can modify alert rule thresholds.");
        }

        if (string.IsNullOrWhiteSpace(ruleType) ||
            !AnomalyRuleCodes.CanonicalByLower.TryGetValue(ruleType.Trim(), out var canonicalRuleType))
        {
            return Result<TenantAlertRuleDto>.Failure("ANOMALY_RULE_NOT_FOUND", $"Unknown alert rule type '{ruleType}'.");
        }

        if (request.ThresholdValue < 0m)
        {
            return Result<TenantAlertRuleDto>.Failure("INVALID_THRESHOLD", "Threshold value cannot be negative.");
        }

        string? validatedConfigJson = null;
        if (!string.IsNullOrWhiteSpace(request.ConfigJson))
        {
            if (!ProposalPayloadHelper.TryNormalizeJsonObject(request.ConfigJson, out var normalized))
            {
                return Result<TenantAlertRuleDto>.Failure("INVALID_CONFIG_JSON", "ConfigJson must be a valid JSON object.");
            }

            validatedConfigJson = normalized;
        }

        var now = _timeProvider.GetUtcNow();
        var defaultRule = AlertRuleDefaults.BuildDefaults(tenantId, now)
            .First(r => string.Equals(r.RuleType, canonicalRuleType, StringComparison.Ordinal));

        var saved = await SqliteRetryHelper.ExecuteAsync(async token =>
            await _db.ExecuteInTenantTransactionAsync(tenantId, async txToken =>
            {
                var tracked = await _db.TenantAlertRules
                    .FirstOrDefaultAsync(r => r.TenantId == tenantId && r.RuleType == canonicalRuleType, txToken)
                    .ConfigureAwait(false);

                if (tracked is null)
                {
                    tracked = defaultRule;
                    tracked.IsEnabled = request.IsEnabled;
                    tracked.ThresholdValue = request.ThresholdValue;
                    if (validatedConfigJson is not null)
                    {
                        tracked.ConfigJson = validatedConfigJson;
                    }
                    _db.TenantAlertRules.Add(tracked);
                }
                else
                {
                    tracked.IsEnabled = request.IsEnabled;
                    tracked.ThresholdValue = request.ThresholdValue;
                    if (validatedConfigJson is not null)
                    {
                        tracked.ConfigJson = validatedConfigJson;
                    }
                    tracked.UpdatedAt = now;
                }

                await _db.SaveChangesAsync(txToken).ConfigureAwait(false);
                _db.Entry(tracked).State = EntityState.Detached;
                return tracked;
            }, token).ConfigureAwait(false),
            () => _db.ChangeTracker.Clear(),
            ct).ConfigureAwait(false);

        await _auditWriter.WriteAsync(new AuditEntry(
            tenantId,
            _tenantContext.UserId,
            AuditActorTypes.Human,
            "AlertRule.Updated",
            "TenantAlertRule",
            saved.Id.ToString("D"),
            PayloadAfterJson: JsonSerializer.Serialize(new
            {
                saved.RuleType,
                saved.IsEnabled,
                saved.ThresholdValue,
                saved.ConfigJson
            }),
            OccurredAt: now), ct).ConfigureAwait(false);

        return Result<TenantAlertRuleDto>.Success(MapRule(saved));
    }

    private async Task<Result<AnomalyDto>> TransitionAnomalyAsync(
        Guid anomalyId,
        string targetStatus,
        int? snoozeDays,
        CancellationToken ct)
    {
        if (!TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<AnomalyDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        var existing = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.Anomalies
                .AsNoTracking()
                .FirstOrDefaultAsync(a => a.Id == anomalyId && a.TenantId == tenantId, token), ct)
            .ConfigureAwait(false);

        if (existing is null)
        {
            return Result<AnomalyDto>.Failure("ANOMALY_NOT_FOUND", "Anomaly was not found.");
        }

        if (!AnomalyQueryService.IsVisibleToRole(existing.VisibleRoles, role))
        {
            return Result<AnomalyDto>.Failure("FORBIDDEN_ROLE", "You do not have permission to manage this anomaly.");
        }

        var now = _timeProvider.GetUtcNow();
        var userId = _tenantContext.UserId;
        var snoozedUntil = snoozeDays.HasValue ? now.AddDays(snoozeDays.Value) : (DateTimeOffset?)null;

        var updated = await SqliteRetryHelper.ExecuteAsync(async token =>
            await _db.ExecuteInTenantTransactionAsync(tenantId, async txToken =>
            {
                var tracked = await _db.Anomalies
                    .FirstOrDefaultAsync(a => a.Id == anomalyId && a.TenantId == tenantId, txToken)
                    .ConfigureAwait(false);

                if (tracked is null)
                {
                    return null;
                }

                tracked.Status = targetStatus;
                tracked.UpdatedAt = now;

                if (targetStatus == AnomalyStatuses.Acknowledged)
                {
                    tracked.AcknowledgedAt = now;
                    tracked.AcknowledgedByUserId = userId;
                    tracked.SnoozedUntil = null;
                }
                else if (targetStatus == AnomalyStatuses.Resolved)
                {
                    tracked.ResolvedAt = now;
                    tracked.ResolvedByUserId = userId;
                    tracked.SnoozedUntil = null;
                }
                else if (targetStatus == AnomalyStatuses.Snoozed)
                {
                    tracked.SnoozedUntil = snoozedUntil;
                }

                await _db.SaveChangesAsync(txToken).ConfigureAwait(false);
                _db.Entry(tracked).State = EntityState.Detached;
                return tracked;
            }, token).ConfigureAwait(false),
            () => _db.ChangeTracker.Clear(),
            ct).ConfigureAwait(false);

        if (updated is null)
        {
            return Result<AnomalyDto>.Failure("ANOMALY_NOT_FOUND", "Anomaly was not found.");
        }

        var auditAction = targetStatus switch
        {
            AnomalyStatuses.Acknowledged => "Anomaly.Acknowledged",
            AnomalyStatuses.Resolved => "Anomaly.Resolved",
            AnomalyStatuses.Snoozed => "Anomaly.Snoozed",
            _ => "Anomaly.Updated"
        };

        await _auditWriter.WriteAsync(new AuditEntry(
            tenantId,
            userId,
            AuditActorTypes.Human,
            auditAction,
            "Anomaly",
            anomalyId.ToString("D"),
            PayloadAfterJson: JsonSerializer.Serialize(new
            {
                anomalyId,
                status = updated.Status,
                snoozedUntil = updated.SnoozedUntil
            }),
            OccurredAt: now), ct).ConfigureAwait(false);

        return Result<AnomalyDto>.Success(MapAnomaly(updated, role));
    }

    private static bool TryGetTenant(ITenantContext context, out Guid tenantId, out string role)
    {
        if (context.TenantId.HasValue && !string.IsNullOrWhiteSpace(context.WorkspaceRole))
        {
            tenantId = context.TenantId.Value;
            role = context.WorkspaceRole;
            return true;
        }

        tenantId = Guid.Empty;
        role = string.Empty;
        return false;
    }

    private static AnomalyDto MapAnomaly(Anomaly a, string callerRole)
    {
        var canSeeCostFields = string.Equals(callerRole, WorkspaceRoles.Owner, StringComparison.Ordinal) ||
                               string.Equals(callerRole, WorkspaceRoles.Accountant, StringComparison.Ordinal);

        var metadataJson = canSeeCostFields
            ? a.MetadataJson
            : ProposalPayloadHelper.RedactCostFieldsFromJson(a.MetadataJson);

        return new AnomalyDto(
            a.Id,
            a.TenantId,
            a.RuleCode,
            a.DedupKey,
            a.Severity,
            a.Title,
            a.Description,
            a.Status,
            a.SnoozedUntil,
            a.DetectedAt,
            a.AcknowledgedAt,
            a.AcknowledgedByUserId,
            a.ResolvedAt,
            a.ResolvedByUserId,
            ScannerTimeHelper.SplitRoles(a.VisibleRoles),
            a.SuggestedActionType,
            a.SuggestedProposalId,
            a.EntityType,
            a.EntityId,
            metadataJson,
            a.CreatedAt,
            a.UpdatedAt);
    }

    private static TenantAlertRuleDto MapRule(TenantAlertRule r) => new(
        r.Id,
        r.TenantId,
        r.RuleType,
        r.DisplayName,
        r.Description,
        r.IsEnabled,
        r.ThresholdValue,
        r.ThresholdUnit,
        r.ConfigJson,
        ScannerTimeHelper.SplitRoles(r.VisibleRoles),
        r.UpdatedAt);
}

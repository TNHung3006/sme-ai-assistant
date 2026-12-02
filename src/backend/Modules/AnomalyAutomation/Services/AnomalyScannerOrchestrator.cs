using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SmeAssistant.Modules.AnomalyAutomation.Abstractions;
using SmeAssistant.Modules.AnomalyAutomation.Contracts;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.AnomalyAutomation.Scanners;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.AnomalyAutomation.Services;

public interface IAnomalyScannerOrchestrator
{
    Task<AnomalyScanRunResult> RunForTenantAsync(Guid tenantId, CancellationToken ct = default);
    Task<int> RunForAllActiveTenantsAsync(CancellationToken ct = default);
}

public sealed class AnomalyScannerOrchestrator : IAnomalyScannerOrchestrator
{
    private readonly AnomalyAutomationDbContext _db;
    private readonly ErpDbContext _erpDb;
    private readonly IdentityDbContext _identityDb;
    private readonly IEnumerable<IAnomalyScanner> _scanners;
    private readonly IApprovalQueueService _approvalQueueService;
    private readonly INotificationDispatcher _notificationDispatcher;
    private readonly IAuditWriter _auditWriter;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AnomalyScannerOrchestrator> _logger;

    public AnomalyScannerOrchestrator(
        AnomalyAutomationDbContext db,
        ErpDbContext erpDb,
        IdentityDbContext identityDb,
        IEnumerable<IAnomalyScanner> scanners,
        IApprovalQueueService approvalQueueService,
        INotificationDispatcher notificationDispatcher,
        IAuditWriter auditWriter,
        TimeProvider timeProvider,
        ILogger<AnomalyScannerOrchestrator> logger)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(erpDb);
        ArgumentNullException.ThrowIfNull(identityDb);
        ArgumentNullException.ThrowIfNull(scanners);
        ArgumentNullException.ThrowIfNull(approvalQueueService);
        ArgumentNullException.ThrowIfNull(notificationDispatcher);
        ArgumentNullException.ThrowIfNull(auditWriter);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _db = db;
        _erpDb = erpDb;
        _identityDb = identityDb;
        _scanners = scanners;
        _approvalQueueService = approvalQueueService;
        _notificationDispatcher = notificationDispatcher;
        _auditWriter = auditWriter;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<int> RunForAllActiveTenantsAsync(CancellationToken ct = default)
    {
        var activeTenantIds = await _identityDb.Tenants
            .AsNoTracking()
            .Where(t => t.IsActive)
            .Select(t => t.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var totalCreated = 0;
        foreach (var tenantId in activeTenantIds)
        {
            try
            {
                var result = await RunForTenantAsync(tenantId, ct).ConfigureAwait(false);
                totalCreated += result.AnomaliesCreated;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "Anomaly scan failed for tenant {TenantId}.", tenantId);
            }
        }

        return totalCreated;
    }

    public async Task<AnomalyScanRunResult> RunForTenantAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
        {
            return new AnomalyScanRunResult(tenantId, 0, 0, 0, 0);
        }

        var tenant = await _identityDb.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == tenantId && t.IsActive, ct)
            .ConfigureAwait(false);

        if (tenant is null)
        {
            return new AnomalyScanRunResult(tenantId, 0, 0, 0, 0);
        }

        var utcNow = _timeProvider.GetUtcNow();
        var localToday = ScannerTimeHelper.GetLocalDate(utcNow, tenant.Timezone);

        var rulesList = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.TenantAlertRules
                .AsNoTracking()
                .Where(r => r.TenantId == tenantId)
                .ToListAsync(token), ct).ConfigureAwait(false);

        var rulesByType = rulesList.ToDictionary(r => r.RuleType, StringComparer.OrdinalIgnoreCase);

        var existingActiveDedupKeys = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.Anomalies
                .AsNoTracking()
                .Where(a => a.TenantId == tenantId
                    && (a.Status == AnomalyStatuses.Open
                        || a.Status == AnomalyStatuses.Acknowledged
                        || (a.Status == AnomalyStatuses.Snoozed && a.SnoozedUntil != null && a.SnoozedUntil > utcNow)))
                .Select(a => a.DedupKey)
                .ToListAsync(token), ct).ConfigureAwait(false);

        var activeKeySet = existingActiveDedupKeys.ToHashSet(StringComparer.Ordinal);

        var scannersExecuted = 0;
        var allCandidates = new List<ScannedAnomalyCandidate>();

        foreach (var scanner in _scanners)
        {
            var effectiveRule = AlertRuleDefaults.GetOrDefault(rulesByType, scanner.RuleCode, tenantId, utcNow);
            if (!effectiveRule.IsEnabled)
            {
                continue;
            }

            scannersExecuted++;
            var scanContext = new AnomalyScanContext(
                tenantId,
                tenant.Name,
                tenant.Timezone,
                tenant.CurrencyCode,
                tenant.ReplyToEmail,
                utcNow,
                localToday,
                effectiveRule);

            var candidates = await _erpDb.ExecuteInTenantTransactionAsync(tenantId,
                token => scanner.ScanAsync(scanContext, token),
                ct).ConfigureAwait(false);

            allCandidates.AddRange(candidates);
        }

        var anomaliesCreated = 0;
        var proposalsDrafted = 0;
        var skippedDuplicates = 0;

        foreach (var candidate in allCandidates)
        {
            if (!activeKeySet.Add(candidate.DedupKey))
            {
                skippedDuplicates++;
                continue;
            }

            var anomalyId = Guid.NewGuid();
            Guid? suggestedProposalId = null;

            if (candidate.DraftProposal is not null)
            {
                var proposalResult = await _approvalQueueService.CreateProposalAsync(
                    candidate.DraftProposal with { SourceReferenceId = anomalyId },
                    ct).ConfigureAwait(false);

                if (proposalResult.IsSuccess)
                {
                    suggestedProposalId = proposalResult.Value;
                    proposalsDrafted++;
                }
            }

            var visibleRolesCsv = string.Join(",", candidate.VisibleRoles
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Select(r => r.Trim())
                .Distinct(StringComparer.Ordinal));

            var anomaly = new Anomaly
            {
                Id = anomalyId,
                TenantId = tenantId,
                RuleCode = candidate.RuleCode,
                DedupKey = candidate.DedupKey,
                Severity = candidate.Severity,
                Title = candidate.Title.Length > 255 ? candidate.Title[..255] : candidate.Title,
                Description = candidate.Description.Length > 2000 ? candidate.Description[..2000] : candidate.Description,
                Status = AnomalyStatuses.Open,
                DetectedAt = utcNow,
                VisibleRoles = visibleRolesCsv,
                SuggestedActionType = candidate.SuggestedActionType,
                SuggestedProposalId = suggestedProposalId,
                EntityType = candidate.EntityType,
                EntityId = candidate.EntityId,
                MetadataJson = string.IsNullOrWhiteSpace(candidate.MetadataJson) ? "{}" : candidate.MetadataJson,
                CreatedAt = utcNow,
                UpdatedAt = utcNow
            };

            await SqliteRetryHelper.ExecuteAsync(async token =>
                await _db.ExecuteInTenantTransactionAsync(tenantId, async txToken =>
                {
                    _db.Anomalies.Add(anomaly);
                    await _db.SaveChangesAsync(txToken).ConfigureAwait(false);
                    _db.Entry(anomaly).State = EntityState.Detached;
                    return true;
                }, token).ConfigureAwait(false),
                () => _db.ChangeTracker.Clear(),
                ct).ConfigureAwait(false);

            anomaliesCreated++;

            await _auditWriter.WriteAsync(new AuditEntry(
                tenantId,
                null,
                AuditActorTypes.System,
                "Anomaly.Detected",
                "Anomaly",
                anomaly.Id.ToString("D"),
                PayloadAfterJson: JsonSerializer.Serialize(new
                {
                    anomaly.Id,
                    anomaly.RuleCode,
                    anomaly.DedupKey,
                    anomaly.Severity,
                    anomaly.SuggestedProposalId
                }),
                OccurredAt: utcNow), ct).ConfigureAwait(false);

            await _notificationDispatcher.DispatchAsync(new NotificationMessage(
                tenantId,
                candidate.VisibleRoles,
                anomaly.Title,
                anomaly.Description,
                anomaly.RuleCode,
                anomaly.Severity,
                "Anomaly",
                anomaly.Id,
                SendEmail: string.Equals(anomaly.Severity, AnomalySeverity.Critical, StringComparison.Ordinal)), ct)
                .ConfigureAwait(false);
        }

        return new AnomalyScanRunResult(
            tenantId,
            scannersExecuted,
            anomaliesCreated,
            proposalsDrafted,
            skippedDuplicates);
    }
}

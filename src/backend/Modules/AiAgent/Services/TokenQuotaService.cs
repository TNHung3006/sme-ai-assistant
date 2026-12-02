using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmeAssistant.Modules.AiAgent.Domain;
using SmeAssistant.Modules.AiAgent.Persistence;
using SmeAssistant.Modules.DocumentRag.Domain;
using SmeAssistant.Modules.DocumentRag.Jobs;
using SmeAssistant.Modules.DocumentRag.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Diagnostics;

namespace SmeAssistant.Modules.AiAgent.Services;

public sealed class AiPricingOptions
{
    public const string SectionName = "Ai:Pricing";

    public decimal DefaultInputPerMillionUsd { get; set; } = 0.50m;
    public decimal DefaultOutputPerMillionUsd { get; set; } = 1.50m;
    public decimal DefaultEmbeddingPerMillionUsd { get; set; } = 0.13m;
    public Dictionary<string, ModelPricingRate> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ModelPricingRate
{
    public decimal InputPerMillionUsd { get; set; }
    public decimal OutputPerMillionUsd { get; set; }
    public decimal EmbeddingPerMillionUsd { get; set; }
}

/// <summary>
/// Database-backed monthly token quota guard, cost tracker, 80%/100% alert dispatcher,
/// and PausedQuota document auto-resumer.
/// </summary>
public sealed class TokenQuotaService : IQuotaService
{
    private readonly AiAgentDbContext _aiDb;
    private readonly IdentityDbContext _identityDb;
    private readonly DocumentRagDbContext _ragDb;
    private readonly INotificationDispatcher _notifications;
    private readonly IAuditWriter _auditWriter;
    private readonly IBackgroundJobClient? _backgroundJobs;
    private readonly IOptionsMonitor<AiPricingOptions> _pricingOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<TokenQuotaService> _logger;

    public TokenQuotaService(
        AiAgentDbContext aiDb,
        IdentityDbContext identityDb,
        DocumentRagDbContext ragDb,
        INotificationDispatcher notifications,
        IAuditWriter auditWriter,
        IOptionsMonitor<AiPricingOptions> pricingOptions,
        TimeProvider timeProvider,
        ILogger<TokenQuotaService> logger,
        IBackgroundJobClient? backgroundJobs = null)
    {
        ArgumentNullException.ThrowIfNull(aiDb);
        ArgumentNullException.ThrowIfNull(identityDb);
        ArgumentNullException.ThrowIfNull(ragDb);
        ArgumentNullException.ThrowIfNull(notifications);
        ArgumentNullException.ThrowIfNull(auditWriter);
        ArgumentNullException.ThrowIfNull(pricingOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _aiDb = aiDb;
        _identityDb = identityDb;
        _ragDb = ragDb;
        _notifications = notifications;
        _auditWriter = auditWriter;
        _pricingOptions = pricingOptions;
        _timeProvider = timeProvider;
        _logger = logger;
        _backgroundJobs = backgroundJobs;
    }

    public async Task<QuotaCheckResult> CheckAvailableAsync(Guid tenantId, CancellationToken ct = default)
    {
        using var activity = SmeAssistantDiagnostics.ActivitySource.StartActivity("Quota.CheckAvailable");
        activity?.SetTag("tenant.id", tenantId);

        if (tenantId == Guid.Empty)
        {
            return new QuotaCheckResult(false, 0, 0, 1.0, "Thiếu thông tin doanh nghiệp.");
        }

        var tenant = await _identityDb.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == tenantId, ct)
            .ConfigureAwait(false);

        if (tenant is null || !tenant.IsActive)
        {
            return new QuotaCheckResult(false, 0, 0, 1.0, "Doanh nghiệp không tồn tại hoặc đang bị tạm khóa.");
        }

        var usageMonth = _timeProvider.GetUtcNow().ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var usedTokens = await _aiDb.ExecuteInTenantTransactionAsync(tenantId, async token =>
            await _aiDb.AiUsageLogs
                .Where(l => l.TenantId == tenantId && l.UsageMonth == usageMonth)
                .Select(l => (long?)l.TotalTokens)
                .SumAsync(token)
                .ConfigureAwait(false) ?? 0L,
            ct).ConfigureAwait(false);

        if (tenant.MonthlyTokenQuota < 0)
        {
            return new QuotaCheckResult(true, long.MaxValue, usedTokens, 0.0);
        }

        if (tenant.MonthlyTokenQuota == 0)
        {
            return new QuotaCheckResult(
                false,
                0,
                usedTokens,
                1.0,
                "Hạn mức token AI hàng tháng đang bằng 0.");
        }

        var quota = tenant.MonthlyTokenQuota;
        var ratio = (double)usedTokens / quota;
        var isAllowed = usedTokens < quota;
        var blockReason = isAllowed
            ? null
            : $"Doanh nghiệp đã đạt 100% hạn mức token AI tháng {usageMonth} ({usedTokens:N0}/{quota:N0}).";

        activity?.SetTag("quota.used", usedTokens);
        activity?.SetTag("quota.limit", quota);
        activity?.SetTag("quota.allowed", isAllowed);

        return new QuotaCheckResult(isAllowed, quota, usedTokens, ratio, blockReason);
    }

    public async Task RecordUsageAsync(AiUsageRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.TenantId == Guid.Empty)
        {
            return;
        }

        using var activity = SmeAssistantDiagnostics.ActivitySource.StartActivity("Quota.RecordUsage");
        activity?.SetTag("tenant.id", record.TenantId);
        activity?.SetTag("ai.operation", record.OperationType);
        activity?.SetTag("ai.model", record.ModelName);

        var promptTokens = Math.Max(0, record.PromptTokens);
        var completionTokens = Math.Max(0, record.CompletionTokens);
        var embeddingTokens = Math.Max(0, record.EmbeddingTokens);
        var totalTokens = promptTokens + completionTokens + embeddingTokens;

        var now = _timeProvider.GetUtcNow();
        var usageMonth = now.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var operationType = string.IsNullOrWhiteSpace(record.OperationType) ? "Unknown" : record.OperationType.Trim();
        var modelName = string.IsNullOrWhiteSpace(record.ModelName) ? "unknown" : record.ModelName.Trim();
        var estimatedCostUsd = record.EstimatedCostUsd > 0m
            ? Math.Round(record.EstimatedCostUsd, 6, MidpointRounding.AwayFromZero)
            : CalculateEstimatedCostUsd(modelName, promptTokens, completionTokens, embeddingTokens);

        var tenant = await _identityDb.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == record.TenantId, ct)
            .ConfigureAwait(false);

        var alertsToDispatch = new List<(int Threshold, Guid AlertId, long UsedTokens, long MonthlyQuota)>();

        var usedThisMonth = await _aiDb.ExecuteInTenantTransactionAsync(record.TenantId, async token =>
        {
            var log = new AiUsageLog
            {
                TenantId = record.TenantId,
                UserId = record.UserId,
                OperationType = operationType.Length > 60 ? operationType[..60] : operationType,
                ModelName = modelName.Length > 100 ? modelName[..100] : modelName,
                PromptTokens = promptTokens,
                CompletionTokens = completionTokens,
                EmbeddingTokens = embeddingTokens,
                TotalTokens = totalTokens,
                EstimatedCostUsd = estimatedCostUsd,
                UsageMonth = usageMonth,
                CreatedAt = now,
                UpdatedAt = now
            };

            _aiDb.AiUsageLogs.Add(log);
            await _aiDb.SaveChangesAsync(token).ConfigureAwait(false);
            _aiDb.Entry(log).State = EntityState.Detached;

            if (tenant is null || tenant.MonthlyTokenQuota <= 0)
            {
                return 0L;
            }

            return await _aiDb.AiUsageLogs
                .Where(l => l.TenantId == record.TenantId && l.UsageMonth == usageMonth)
                .Select(l => (long?)l.TotalTokens)
                .SumAsync(token)
                .ConfigureAwait(false) ?? 0L;
        }, ct).ConfigureAwait(false);

        if (tenant is not null && tenant.MonthlyTokenQuota > 0)
        {
            var quota = tenant.MonthlyTokenQuota;
            var crossed100 = usedThisMonth >= quota;
            var crossed80 = (decimal)usedThisMonth * 100m >= (decimal)quota * 80m;

            if (crossed80 || crossed100)
            {
                var existingThresholds = await _aiDb.ExecuteInTenantTransactionAsync(record.TenantId, async token =>
                    await _aiDb.TenantQuotaAlerts
                        .AsNoTracking()
                        .Where(a => a.TenantId == record.TenantId && a.UsageMonth == usageMonth)
                        .Select(a => a.ThresholdPercent)
                        .ToListAsync(token)
                        .ConfigureAwait(false),
                    ct).ConfigureAwait(false);

                var thresholdSet = existingThresholds.ToHashSet();

                if (crossed80 && !thresholdSet.Contains(80))
                {
                    var alert80 = await TryInsertAlertMarkerInTransactionAsync(
                        record.TenantId, usageMonth, 80, usedThisMonth, quota, now, ct).ConfigureAwait(false);
                    if (alert80 is not null && !crossed100)
                    {
                        alertsToDispatch.Add((80, alert80.Id, usedThisMonth, quota));
                    }
                }

                if (crossed100 && !thresholdSet.Contains(100))
                {
                    var alert100 = await TryInsertAlertMarkerInTransactionAsync(
                        record.TenantId, usageMonth, 100, usedThisMonth, quota, now, ct).ConfigureAwait(false);
                    if (alert100 is not null)
                    {
                        alertsToDispatch.Add((100, alert100.Id, usedThisMonth, quota));
                    }
                }
            }
        }

        if (tenant is null || alertsToDispatch.Count == 0)
        {
            return;
        }

        foreach (var (threshold, alertId, usedTokens, monthlyQuota) in alertsToDispatch)
        {
            await DispatchThresholdAlertAsync(tenant.Id, tenant.Name, tenant.Slug, usageMonth, threshold, alertId, usedTokens, monthlyQuota, now, ct)
                .ConfigureAwait(false);
        }
    }

    public Task ResumePausedDocumentsAsync(Guid tenantId, CancellationToken ct = default)
        => ResumePausedDocumentsAndCountAsync(tenantId, ct);

    public async Task<int> ResumePausedDocumentsAndCountAsync(Guid tenantId, CancellationToken ct = default)
    {
        using var activity = SmeAssistantDiagnostics.ActivitySource.StartActivity("Quota.ResumePausedDocuments");
        activity?.SetTag("tenant.id", tenantId);

        var check = await CheckAvailableAsync(tenantId, ct).ConfigureAwait(false);
        if (!check.IsAllowed)
        {
            return 0;
        }

        var now = _timeProvider.GetUtcNow();
        var resumedIds = await _ragDb.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var pausedDocs = await _ragDb.Documents
                .Where(d => d.TenantId == tenantId && d.Status == DocumentStatuses.PausedQuota && d.DeletedAt == null)
                .ToListAsync(token)
                .ConfigureAwait(false);

            if (pausedDocs.Count == 0)
            {
                return new List<Guid>();
            }

            foreach (var doc in pausedDocs)
            {
                doc.Status = DocumentStatuses.Pending;
                doc.ErrorMessage = null;
                doc.UpdatedAt = now;
                doc.Version++;
            }

            await _ragDb.SaveChangesAsync(token).ConfigureAwait(false);
            foreach (var doc in pausedDocs)
            {
                _ragDb.Entry(doc).State = EntityState.Detached;
            }

            return pausedDocs.Select(d => d.Id).ToList();
        }, ct).ConfigureAwait(false);

        if (resumedIds.Count == 0)
        {
            return 0;
        }

        foreach (var docId in resumedIds)
        {
            _backgroundJobs?.Enqueue<IndexDocumentJob>(job => job.ExecuteAsync(tenantId, docId, CancellationToken.None));
        }

        _logger.LogInformation(
            "Resumed {ResumedCount} PausedQuota document(s) for tenant {TenantId} after quota increase.",
            resumedIds.Count,
            tenantId);

        await _auditWriter.WriteAsync(new AuditEntry(
            tenantId,
            null,
            "System",
            "Documents.ResumedAfterQuotaIncrease",
            "Document",
            null,
            PayloadAfterJson: JsonSerializer.Serialize(new { resumedCount = resumedIds.Count, documentIds = resumedIds }),
            OccurredAt: now), ct).ConfigureAwait(false);

        return resumedIds.Count;
    }

    private async Task<TenantQuotaAlert?> TryInsertAlertMarkerInTransactionAsync(
        Guid tenantId,
        string usageMonth,
        int thresholdPercent,
        long usedTokens,
        long monthlyQuota,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var marker = new TenantQuotaAlert
        {
            TenantId = tenantId,
            UsageMonth = usageMonth,
            ThresholdPercent = thresholdPercent,
            UsedTokensAtTrigger = usedTokens,
            MonthlyQuotaAtTrigger = monthlyQuota,
            NotifiedAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };

        try
        {
            return await _aiDb.ExecuteInTenantTransactionAsync(tenantId, async token =>
            {
                _aiDb.TenantQuotaAlerts.Add(marker);
                await _aiDb.SaveChangesAsync(token).ConfigureAwait(false);
                _aiDb.Entry(marker).State = EntityState.Detached;
                return marker;
            }, ct).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            _aiDb.Entry(marker).State = EntityState.Detached;
            return null;
        }
    }

    private async Task DispatchThresholdAlertAsync(
        Guid tenantId,
        string tenantName,
        string tenantSlug,
        string usageMonth,
        int threshold,
        Guid alertId,
        long usedTokens,
        long monthlyQuota,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var pct = monthlyQuota > 0 ? Math.Round((double)usedTokens * 100.0 / monthlyQuota, 2) : 100.0;
        var is100 = threshold >= 100;

        var title = is100
            ? "Đã đạt 100% hạn mức token AI hàng tháng"
            : "Cảnh báo hạn mức token AI đã đạt 80%";

        var body = is100
            ? $"Doanh nghiệp {tenantName} đã sử dụng hết hạn mức {monthlyQuota:N0} token AI tháng {usageMonth} ({usedTokens:N0} token, {pct:0.##}%). Các tác vụ AI Chat, Vision OCR và Embedding tạm dừng; ERP và quét bất thường vẫn hoạt động bình thường."
            : $"Doanh nghiệp {tenantName} đã sử dụng {usedTokens:N0}/{monthlyQuota:N0} token AI tháng {usageMonth} ({pct:0.##}%). Vui lòng theo dõi mức sử dụng hoặc liên hệ quản trị viên nền tảng để nâng hạn mức.";

        _logger.LogWarning(
            "PlatformAdmin Alert: Tenant {TenantId} ({TenantSlug}) reached {ThresholdPercent}% monthly AI token quota ({UsedTokens}/{MonthlyQuota}) for {UsageMonth}.",
            tenantId,
            tenantSlug,
            threshold,
            usedTokens,
            monthlyQuota,
            usageMonth);

        await _notifications.DispatchAsync(new NotificationMessage(
            TenantId: tenantId,
            TargetRoles: [WorkspaceRoles.Owner, SystemRoles.PlatformAdmin],
            Title: title,
            Body: body,
            Category: "TokenQuota",
            Severity: is100 ? "Critical" : "Warning",
            ReferenceType: "TenantQuotaAlert",
            ReferenceId: alertId,
            SendEmail: is100), ct).ConfigureAwait(false);

        await _auditWriter.WriteAsync(new AuditEntry(
            tenantId,
            null,
            "System",
            is100 ? "Tenant.TokenQuotaReached100" : "Tenant.TokenQuotaWarning80",
            "TenantQuotaAlert",
            alertId.ToString("D"),
            PayloadAfterJson: JsonSerializer.Serialize(new
            {
                usageMonth,
                thresholdPercent = threshold,
                usedTokens,
                monthlyQuota,
                usagePercent = pct
            }),
            OccurredAt: now), ct).ConfigureAwait(false);
    }

    private decimal CalculateEstimatedCostUsd(
        string modelName,
        int promptTokens,
        int completionTokens,
        int embeddingTokens)
    {
        var opts = _pricingOptions.CurrentValue;
        decimal inputRate = opts.DefaultInputPerMillionUsd;
        decimal outputRate = opts.DefaultOutputPerMillionUsd;
        decimal embeddingRate = opts.DefaultEmbeddingPerMillionUsd;

        if (!string.IsNullOrWhiteSpace(modelName) && opts.Models.TryGetValue(modelName, out var modelRate))
        {
            if (modelRate.InputPerMillionUsd > 0m)
            {
                inputRate = modelRate.InputPerMillionUsd;
            }

            if (modelRate.OutputPerMillionUsd > 0m)
            {
                outputRate = modelRate.OutputPerMillionUsd;
            }

            if (modelRate.EmbeddingPerMillionUsd > 0m)
            {
                embeddingRate = modelRate.EmbeddingPerMillionUsd;
            }
        }

        var cost =
            (promptTokens / 1_000_000m) * inputRate +
            (completionTokens / 1_000_000m) * outputRate +
            (embeddingTokens / 1_000_000m) * embeddingRate;

        return Math.Round(cost, 6, MidpointRounding.AwayFromZero);
    }
}

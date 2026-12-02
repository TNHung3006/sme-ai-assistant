using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.AnomalyAutomation.Abstractions;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.AnomalyAutomation.Scanners;

/// <summary>
/// Compares yesterday's confirmed/completed revenue against a rolling 30-day same-weekday baseline
/// when at least 14 historical baseline days exist. Zero LLM calls.
/// </summary>
public sealed class RevenueDropScanner : IAnomalyScanner
{
    private readonly ErpDbContext _erpDb;

    public RevenueDropScanner(ErpDbContext erpDb)
    {
        ArgumentNullException.ThrowIfNull(erpDb);
        _erpDb = erpDb;
    }

    public string RuleCode => AnomalyRuleCodes.RevenueDrop;

    public async Task<IReadOnlyList<ScannedAnomalyCandidate>> ScanAsync(
        AnomalyScanContext context,
        CancellationToken ct = default)
    {
        var yesterday = context.LocalToday.AddDays(-1);
        var windowStart = yesterday.AddDays(-30);

        var orders = await _erpDb.SalesOrders
            .AsNoTracking()
            .Where(o => o.TenantId == context.TenantId
                && o.OrderDate >= windowStart
                && o.OrderDate <= yesterday
                && (o.Status == SalesOrderStatuses.Confirmed || o.Status == SalesOrderStatuses.Completed))
            .Select(o => new { o.OrderDate, o.TotalAmount })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (orders.Count == 0)
        {
            return [];
        }

        var revenueByDay = orders
            .GroupBy(o => o.OrderDate)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.TotalAmount));

        var baselineDays = revenueByDay
            .Where(kv => kv.Key < yesterday)
            .ToList();

        var minBaselineDays = Math.Max(1, ScannerTimeHelper.ReadConfigInt(context.Rule.ConfigJson, "minBaselineDays", 14));
        if (baselineDays.Count < minBaselineDays)
        {
            return [];
        }

        var sameWeekdayValues = baselineDays
            .Where(kv => kv.Key.DayOfWeek == yesterday.DayOfWeek)
            .Select(kv => kv.Value)
            .ToList();

        var referenceSeries = sameWeekdayValues.Count >= 2
            ? sameWeekdayValues
            : baselineDays.Select(kv => kv.Value).ToList();

        var baselineMean = referenceSeries.Average();
        if (baselineMean <= 0m)
        {
            return [];
        }

        var yesterdayRevenue = revenueByDay.GetValueOrDefault(yesterday, 0m);
        if (yesterdayRevenue >= baselineMean)
        {
            return [];
        }

        var dropPercent = ((baselineMean - yesterdayRevenue) / baselineMean) * 100m;
        var dropThreshold = context.Rule.ThresholdValue > 0m ? context.Rule.ThresholdValue : 30m;
        var zScoreThreshold = (double)ScannerTimeHelper.ReadConfigDecimal(context.Rule.ConfigJson, "zScoreThreshold", -2.0m);

        double? zScore = null;
        if (referenceSeries.Count >= 2)
        {
            var meanD = (double)baselineMean;
            var variance = referenceSeries.Sum(v => Math.Pow((double)v - meanD, 2)) / referenceSeries.Count;
            var stdDev = Math.Sqrt(variance);
            if (stdDev > 0.0001d)
            {
                zScore = ((double)yesterdayRevenue - meanD) / stdDev;
            }
        }

        var triggeredByDrop = dropPercent > dropThreshold;
        var triggeredByZScore = zScore.HasValue && zScore.Value < zScoreThreshold;
        if (!triggeredByDrop && !triggeredByZScore)
        {
            return [];
        }

        var severity = (dropPercent >= 50m || (zScore.HasValue && zScore.Value <= -3.0d))
            ? AnomalySeverity.Critical
            : AnomalySeverity.Warning;

        var dedupKey = $"{AnomalyRuleCodes.RevenueDrop}:{yesterday:yyyy-MM-dd}";
        var title = $"Doanh thu ngày {yesterday:dd/MM/yyyy} giảm {dropPercent:N1}%";
        var description =
            $"Doanh thu ngày {yesterday:dd/MM/yyyy} đạt {yesterdayRevenue.ToString("N0", CultureInfo.InvariantCulture)} {context.CurrencyCode}, " +
            $"giảm {dropPercent:N1}% so với mức chuẩn {baselineMean.ToString("N0", CultureInfo.InvariantCulture)} {context.CurrencyCode} " +
            $"({baselineDays.Count} ngày dữ liệu lịch sử).";

        var roles = ScannerTimeHelper.SplitRoles(context.Rule.VisibleRoles);
        if (roles.Count == 0)
        {
            roles = [WorkspaceRoles.Owner, WorkspaceRoles.Accountant];
        }

        var reportSubject = $"[{context.TenantName}] Báo cáo cảnh báo sụt giảm doanh thu ngày {yesterday:dd/MM/yyyy}";
        var reportBody =
            $"Kính gửi Ban lãnh đạo {context.TenantName},\n\n" +
            $"Hệ thống ghi nhận doanh thu ngày {yesterday:dd/MM/yyyy} là {yesterdayRevenue.ToString("N0", CultureInfo.InvariantCulture)} {context.CurrencyCode}, " +
            $"giảm {dropPercent:N1}% so với mức trung bình cùng thứ {baselineMean.ToString("N0", CultureInfo.InvariantCulture)} {context.CurrencyCode}.\n\n" +
            "Đính kèm báo cáo tổng hợp tình hình kinh doanh 30 ngày gần nhất để Quý vị kiểm tra nguyên nhân và điều chỉnh kịp thời.";

        var payloadJson = JsonSerializer.Serialize(new
        {
            reportType = "revenue",
            format = "xlsx",
            lookbackDays = 30,
            toEmail = string.IsNullOrWhiteSpace(context.ReplyToEmail) ? null : context.ReplyToEmail,
            subject = reportSubject,
            body = reportBody,
            targetDate = yesterday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            yesterdayRevenue,
            baselineMean,
            dropPercent = Math.Round(dropPercent, 2)
        });

        var draftProposal = new CreateProposalRequest(
            context.TenantId,
            ActionTypes.GenerateAndSendReport,
            $"Xuất báo cáo doanh thu ngày {yesterday:dd/MM/yyyy}",
            description,
            payloadJson,
            "AnomalyScanner");

        var metadataJson = JsonSerializer.Serialize(new
        {
            targetDate = yesterday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            yesterdayRevenue,
            baselineMean = Math.Round(baselineMean, 2),
            baselineDaysCount = baselineDays.Count,
            sameWeekdaySampleCount = sameWeekdayValues.Count,
            dropPercent = Math.Round(dropPercent, 2),
            zScore = zScore.HasValue ? Math.Round(zScore.Value, 3) : (double?)null
        });

        return
        [
            new ScannedAnomalyCandidate(
                AnomalyRuleCodes.RevenueDrop,
                dedupKey,
                severity,
                title,
                description,
                roles,
                ActionTypes.GenerateAndSendReport,
                "SalesOrder",
                null,
                metadataJson,
                draftProposal)
        ];
    }
}

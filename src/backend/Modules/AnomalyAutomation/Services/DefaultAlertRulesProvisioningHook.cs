using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Services;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.AnomalyAutomation.Services;

internal static class AlertRuleDefaults
{
    public static IReadOnlyList<TenantAlertRule> BuildDefaults(Guid tenantId, DateTimeOffset now) =>
    [
        new TenantAlertRule
        {
            TenantId = tenantId,
            RuleType = AnomalyRuleCodes.RevenueDrop,
            DisplayName = "Sụt giảm doanh thu bất thường",
            Description = "Cảnh báo khi doanh thu ngày hôm qua giảm quá ngưỡng % (mặc định 30%) so với trung bình cùng thứ trong 30 ngày gần nhất (tối thiểu 14 ngày dữ liệu).",
            IsEnabled = true,
            ThresholdValue = 30m,
            ThresholdUnit = "%",
            ConfigJson = "{\"minBaselineDays\":14,\"zScoreThreshold\":-2.0}",
            VisibleRoles = $"{WorkspaceRoles.Owner},{WorkspaceRoles.Accountant}",
            CreatedAt = now,
            UpdatedAt = now
        },
        new TenantAlertRule
        {
            TenantId = tenantId,
            RuleType = AnomalyRuleCodes.LowStock,
            DisplayName = "Tồn kho thấp & Tốc độ tiêu thụ nhanh",
            Description = "Cảnh báo khi tồn kho <= điểm đặt hàng lại (x hệ số ngưỡng) hoặc số ngày tồn kho còn lại < thời gian giao hàng nhà cung cấp.",
            IsEnabled = true,
            ThresholdValue = 1m,
            ThresholdUnit = "x điểm đặt lại",
            ConfigJson = "{\"salesLookbackDays\":14,\"targetSupplyDays\":30}",
            VisibleRoles = $"{WorkspaceRoles.Owner},{WorkspaceRoles.WarehouseManager}",
            CreatedAt = now,
            UpdatedAt = now
        },
        new TenantAlertRule
        {
            TenantId = tenantId,
            RuleType = AnomalyRuleCodes.DeadStock,
            DisplayName = "Hàng tồn kho chậm luân chuyển",
            Description = "Cảnh báo các sản phẩm còn tồn kho nhưng không phát sinh đơn bán trong N ngày gần nhất (mặc định 60 ngày).",
            IsEnabled = true,
            ThresholdValue = 60m,
            ThresholdUnit = "ngày",
            ConfigJson = "{\"lookbackDays\":60}",
            VisibleRoles = $"{WorkspaceRoles.Owner},{WorkspaceRoles.WarehouseManager}",
            CreatedAt = now,
            UpdatedAt = now
        },
        new TenantAlertRule
        {
            TenantId = tenantId,
            RuleType = AnomalyRuleCodes.ContractExpiring,
            DisplayName = "Hợp đồng sắp hết hạn",
            Description = "Cảnh báo các hợp đồng đang hiệu lực sắp hết hạn trong vòng N ngày (mốc 30, 15, 7 ngày).",
            IsEnabled = true,
            ThresholdValue = 30m,
            ThresholdUnit = "ngày",
            ConfigJson = "{\"buckets\":[30,15,7]}",
            VisibleRoles = $"{WorkspaceRoles.Owner},{WorkspaceRoles.Accountant}",
            CreatedAt = now,
            UpdatedAt = now
        },
        new TenantAlertRule
        {
            TenantId = tenantId,
            RuleType = AnomalyRuleCodes.InvoiceOverdue,
            DisplayName = "Hóa đơn quá hạn thanh toán",
            Description = "Cảnh báo các hóa đơn chưa thanh toán đủ đã quá hạn từ N ngày trở lên (mặc định 1 ngày).",
            IsEnabled = true,
            ThresholdValue = 1m,
            ThresholdUnit = "ngày",
            ConfigJson = "{\"minDaysOverdue\":1}",
            VisibleRoles = $"{WorkspaceRoles.Owner},{WorkspaceRoles.Accountant}",
            CreatedAt = now,
            UpdatedAt = now
        }
    ];

    public static TenantAlertRule GetOrDefault(
        IReadOnlyDictionary<string, TenantAlertRule> rulesByType,
        string ruleType,
        Guid tenantId,
        DateTimeOffset now)
    {
        if (rulesByType.TryGetValue(ruleType, out var existing))
        {
            return existing;
        }

        return BuildDefaults(tenantId, now).First(r => string.Equals(r.RuleType, ruleType, StringComparison.Ordinal));
    }
}

/// <summary>
/// Seeds the 5 default tenant alert rules whenever PlatformAdmin provisions a new SME workspace.
/// </summary>
public sealed class DefaultAlertRulesProvisioningHook : ITenantProvisioningHook
{
    private readonly AnomalyAutomationDbContext _db;
    private readonly TimeProvider _timeProvider;

    public DefaultAlertRulesProvisioningHook(AnomalyAutomationDbContext db, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _db = db;
        _timeProvider = timeProvider;
    }

    public async Task OnTenantProvisionedAsync(TenantProvisionedContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var now = _timeProvider.GetUtcNow();
        var defaults = AlertRuleDefaults.BuildDefaults(context.Tenant.Id, now);

        await SqliteRetryHelper.ExecuteAsync(async token =>
            await _db.ExecuteInTenantTransactionAsync(context.Tenant.Id, async txToken =>
            {
                var existingTypes = await _db.TenantAlertRules
                    .AsNoTracking()
                    .Where(r => r.TenantId == context.Tenant.Id)
                    .Select(r => r.RuleType)
                    .ToListAsync(txToken)
                    .ConfigureAwait(false);

                var existingSet = existingTypes.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var toInsert = defaults.Where(d => !existingSet.Contains(d.RuleType)).ToList();
                if (toInsert.Count == 0)
                {
                    return 0;
                }

                _db.TenantAlertRules.AddRange(toInsert);
                await _db.SaveChangesAsync(txToken).ConfigureAwait(false);
                _db.ChangeTracker.Clear();
                return toInsert.Count;
            }, token).ConfigureAwait(false),
            () => _db.ChangeTracker.Clear(),
            ct).ConfigureAwait(false);
    }
}

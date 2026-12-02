using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.AiAgent.Contracts;
using SmeAssistant.Modules.AiAgent.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.AiAgent.Services;

public interface IAiUsageQueryService
{
    Task<Result<WorkspaceAiUsageSummaryDto>> GetWorkspaceUsageAsync(string? usageMonth = null, CancellationToken ct = default);
    Task<Result<PlatformAiUsageSummaryDto>> GetPlatformUsageAsync(string? usageMonth = null, CancellationToken ct = default);
}

public sealed class AiUsageQueryService : IAiUsageQueryService
{
    private static readonly Regex YearMonthRegex = new(@"^\d{4}-(0[1-9]|1[0-2])$", RegexOptions.Compiled);

    private readonly AiAgentDbContext _aiDb;
    private readonly IdentityDbContext _identityDb;
    private readonly ITenantContext _tenantContext;
    private readonly TimeProvider _timeProvider;

    public AiUsageQueryService(
        AiAgentDbContext aiDb,
        IdentityDbContext identityDb,
        ITenantContext tenantContext,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(aiDb);
        ArgumentNullException.ThrowIfNull(identityDb);
        ArgumentNullException.ThrowIfNull(tenantContext);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _aiDb = aiDb;
        _identityDb = identityDb;
        _tenantContext = tenantContext;
        _timeProvider = timeProvider;
    }

    public async Task<Result<WorkspaceAiUsageSummaryDto>> GetWorkspaceUsageAsync(
        string? usageMonth = null,
        CancellationToken ct = default)
    {
        if (!_tenantContext.TenantId.HasValue || string.IsNullOrWhiteSpace(_tenantContext.WorkspaceRole))
        {
            return Result<WorkspaceAiUsageSummaryDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!string.Equals(_tenantContext.WorkspaceRole, WorkspaceRoles.Owner, StringComparison.Ordinal))
        {
            return Result<WorkspaceAiUsageSummaryDto>.Failure("FORBIDDEN_ROLE", "Only workspace Owner can view AI usage summary.");
        }

        var resolvedMonth = ResolveUsageMonth(usageMonth);
        if (resolvedMonth is null)
        {
            return Result<WorkspaceAiUsageSummaryDto>.Failure("INVALID_USAGE_MONTH", "Usage month must use yyyy-MM format.");
        }

        var tenantId = _tenantContext.TenantId.Value;
        var tenant = await _identityDb.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == tenantId, ct)
            .ConfigureAwait(false);

        if (tenant is null)
        {
            return Result<WorkspaceAiUsageSummaryDto>.Failure("TENANT_NOT_FOUND", "Tenant workspace was not found.");
        }

        var logs = await _aiDb.ExecuteInTenantTransactionAsync(tenantId, async token =>
            await _aiDb.AiUsageLogs
                .AsNoTracking()
                .Where(l => l.TenantId == tenantId && l.UsageMonth == resolvedMonth)
                .Select(l => new
                {
                    l.OperationType,
                    l.PromptTokens,
                    l.CompletionTokens,
                    l.EmbeddingTokens,
                    l.TotalTokens,
                    l.EstimatedCostUsd
                })
                .ToListAsync(token)
                .ConfigureAwait(false),
            ct).ConfigureAwait(false);

        var usedTokens = logs.Sum(l => (long)l.TotalTokens);
        var estimatedCostUsd = Math.Round(logs.Sum(l => l.EstimatedCostUsd), 6, MidpointRounding.AwayFromZero);
        var quota = tenant.MonthlyTokenQuota;
        var usagePercent = quota > 0
            ? Math.Round((double)usedTokens * 100.0 / quota, 2)
            : 0.0;
        var isExhausted = quota == 0 || (quota > 0 && usedTokens >= quota);

        var breakdown = logs
            .GroupBy(l => l.OperationType, StringComparer.Ordinal)
            .OrderByDescending(g => g.Sum(x => (long)x.TotalTokens))
            .Select(g => new AiUsageOperationBreakdownDto(
                g.Key,
                g.Count(),
                g.Sum(x => (long)x.PromptTokens),
                g.Sum(x => (long)x.CompletionTokens),
                g.Sum(x => (long)x.EmbeddingTokens),
                g.Sum(x => (long)x.TotalTokens),
                Math.Round(g.Sum(x => x.EstimatedCostUsd), 6, MidpointRounding.AwayFromZero)))
            .ToList();

        return Result<WorkspaceAiUsageSummaryDto>.Success(new WorkspaceAiUsageSummaryDto(
            tenantId,
            resolvedMonth,
            quota,
            usedTokens,
            usagePercent,
            estimatedCostUsd,
            isExhausted,
            breakdown));
    }

    public async Task<Result<PlatformAiUsageSummaryDto>> GetPlatformUsageAsync(
        string? usageMonth = null,
        CancellationToken ct = default)
    {
        if (!_tenantContext.IsPlatformAdmin)
        {
            return Result<PlatformAiUsageSummaryDto>.Failure("FORBIDDEN", "Only PlatformAdmin can view platform-wide AI usage.");
        }

        var resolvedMonth = ResolveUsageMonth(usageMonth);
        if (resolvedMonth is null)
        {
            return Result<PlatformAiUsageSummaryDto>.Failure("INVALID_USAGE_MONTH", "Usage month must use yyyy-MM format.");
        }

        var tenants = await _identityDb.Tenants
            .AsNoTracking()
            .OrderBy(t => t.Name)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        IReadOnlyDictionary<Guid, (long TotalTokens, decimal EstimatedCostUsd)> usageByTenant;
        if (_aiDb.Database.IsNpgsql())
        {
            var rows = await _aiDb.Database
                .SqlQuery<PlatformTenantUsageRow>($"""
                    SELECT tenant_id AS "TenantId",
                           total_tokens AS "TotalTokens",
                           estimated_cost_usd AS "EstimatedCostUsd"
                    FROM fn_list_platform_ai_usage({resolvedMonth})
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            usageByTenant = rows.ToDictionary(r => r.TenantId, r => (r.TotalTokens, r.EstimatedCostUsd));
        }
        else
        {
            var rows = await _aiDb.AiUsageLogs
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(l => l.UsageMonth == resolvedMonth)
                .Select(l => new { l.TenantId, l.TotalTokens, l.EstimatedCostUsd })
                .ToListAsync(ct)
                .ConfigureAwait(false);

            usageByTenant = rows
                .GroupBy(r => r.TenantId)
                .ToDictionary(
                    g => g.Key,
                    g => (g.Sum(x => (long)x.TotalTokens), Math.Round(g.Sum(x => x.EstimatedCostUsd), 6, MidpointRounding.AwayFromZero)));
        }

        var tenantDtos = tenants.Select(t =>
        {
            var (used, cost) = usageByTenant.TryGetValue(t.Id, out var agg) ? agg : (0L, 0m);
            var pct = t.MonthlyTokenQuota > 0
                ? Math.Round((double)used * 100.0 / t.MonthlyTokenQuota, 2)
                : 0.0;
            var isExhausted = t.MonthlyTokenQuota == 0 || (t.MonthlyTokenQuota > 0 && used >= t.MonthlyTokenQuota);

            return new PlatformTenantAiUsageDto(
                t.Id,
                t.Name,
                t.Slug,
                t.IsActive,
                t.MonthlyTokenQuota,
                used,
                pct,
                cost,
                isExhausted);
        }).ToList();

        var totalUsed = tenantDtos.Sum(t => t.UsedTokens);
        var totalCost = Math.Round(tenantDtos.Sum(t => t.EstimatedCostUsd), 6, MidpointRounding.AwayFromZero);

        return Result<PlatformAiUsageSummaryDto>.Success(new PlatformAiUsageSummaryDto(
            resolvedMonth,
            totalUsed,
            totalCost,
            tenantDtos));
    }

    private string? ResolveUsageMonth(string? usageMonth)
    {
        if (string.IsNullOrWhiteSpace(usageMonth))
        {
            return _timeProvider.GetUtcNow().ToString("yyyy-MM", CultureInfo.InvariantCulture);
        }

        var trimmed = usageMonth.Trim();
        return YearMonthRegex.IsMatch(trimmed) ? trimmed : null;
    }

    private sealed class PlatformTenantUsageRow
    {
        public Guid TenantId { get; set; }
        public long TotalTokens { get; set; }
        public decimal EstimatedCostUsd { get; set; }
    }
}

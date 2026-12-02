using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.AnomalyAutomation.Contracts;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.Modules.AnomalyAutomation.Scanners;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.AnomalyAutomation.Services;

public interface IDashboardSummaryService
{
    Task<Result<DashboardSummaryDto>> GetSummaryAsync(CancellationToken ct = default);
}

public sealed class DashboardSummaryService : IDashboardSummaryService
{
    private readonly ErpDbContext _erpDb;
    private readonly IdentityDbContext _identityDb;
    private readonly IAnomalyQueryService _anomalyQuery;
    private readonly IApprovalWorkflowService _approvalWorkflow;
    private readonly ITenantContext _tenantContext;
    private readonly TimeProvider _timeProvider;

    public DashboardSummaryService(
        ErpDbContext erpDb,
        IdentityDbContext identityDb,
        IAnomalyQueryService anomalyQuery,
        IApprovalWorkflowService approvalWorkflow,
        ITenantContext tenantContext,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(erpDb);
        ArgumentNullException.ThrowIfNull(identityDb);
        ArgumentNullException.ThrowIfNull(anomalyQuery);
        ArgumentNullException.ThrowIfNull(approvalWorkflow);
        ArgumentNullException.ThrowIfNull(tenantContext);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _erpDb = erpDb;
        _identityDb = identityDb;
        _anomalyQuery = anomalyQuery;
        _approvalWorkflow = approvalWorkflow;
        _tenantContext = tenantContext;
        _timeProvider = timeProvider;
    }

    public async Task<Result<DashboardSummaryDto>> GetSummaryAsync(CancellationToken ct = default)
    {
        if (!_tenantContext.TenantId.HasValue || string.IsNullOrWhiteSpace(_tenantContext.WorkspaceRole))
        {
            return Result<DashboardSummaryDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        var tenantId = _tenantContext.TenantId.Value;
        var role = _tenantContext.WorkspaceRole;
        var utcNow = _timeProvider.GetUtcNow();

        var tenant = await _identityDb.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == tenantId, ct)
            .ConfigureAwait(false);

        if (tenant is null)
        {
            return Result<DashboardSummaryDto>.Failure("TENANT_NOT_FOUND", "Workspace tenant was not found.");
        }

        var localToday = ScannerTimeHelper.GetLocalDate(utcNow, tenant.Timezone);
        var revenueCutoff = localToday.AddDays(-30);
        var deadStockCutoff = localToday.AddDays(-60);
        var expiringCutoff = localToday.AddDays(30);

        var isSalesStaff = string.Equals(role, WorkspaceRoles.SalesStaff, StringComparison.Ordinal);
        var canSeeSales = role is WorkspaceRoles.Owner or WorkspaceRoles.Accountant || isSalesStaff;
        var canSeeFinance = role is WorkspaceRoles.Owner or WorkspaceRoles.Accountant;
        var canSeeWarehouse = role is WorkspaceRoles.Owner or WorkspaceRoles.WarehouseManager;

        decimal? revenue30d = null;
        int? ordersCount30d = null;
        int? lowStockCount = null;
        int? deadStockCount = null;
        int? overdueInvoicesCount = null;
        decimal? overdueAmount = null;
        int? expiringContractsCount = null;

        await _erpDb.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            if (canSeeSales)
            {
                if (isSalesStaff && !_tenantContext.UserId.HasValue)
                {
                    ordersCount30d = 0;
                    revenue30d = 0m;
                }
                else
                {
                    var salesQuery = _erpDb.SalesOrders
                        .AsNoTracking()
                        .Where(o => o.TenantId == tenantId
                            && o.OrderDate >= revenueCutoff
                            && (o.Status == SalesOrderStatuses.Confirmed || o.Status == SalesOrderStatuses.Completed));

                    if (isSalesStaff)
                    {
                        var repId = _tenantContext.UserId!.Value;
                        salesQuery = salesQuery.Where(o => o.SalesRepId == repId);
                    }

                    var orders = await salesQuery
                        .Select(o => o.TotalAmount)
                        .ToListAsync(token)
                        .ConfigureAwait(false);

                    ordersCount30d = orders.Count;
                    revenue30d = orders.Sum();
                }
            }

            if (canSeeFinance)
            {
                var overdue = await _erpDb.Invoices
                    .AsNoTracking()
                    .Where(i => i.TenantId == tenantId
                        && (i.Status == InvoiceStatuses.Unpaid || i.Status == InvoiceStatuses.PartiallyPaid || i.Status == InvoiceStatuses.Overdue)
                        && i.TotalAmount > i.PaidAmount
                        && i.DueDate < localToday)
                    .Select(i => new { i.TotalAmount, i.PaidAmount })
                    .ToListAsync(token)
                    .ConfigureAwait(false);

                overdueInvoicesCount = overdue.Count;
                overdueAmount = overdue.Sum(x => x.TotalAmount - x.PaidAmount);

                expiringContractsCount = await _erpDb.Contracts
                    .AsNoTracking()
                    .CountAsync(c => c.TenantId == tenantId
                        && c.Status == ContractStatuses.Active
                        && c.EndDate >= localToday
                        && c.EndDate <= expiringCutoff, token)
                    .ConfigureAwait(false);
            }

            if (canSeeWarehouse)
            {
                var products = await _erpDb.Products
                    .AsNoTracking()
                    .Where(p => p.TenantId == tenantId && p.IsActive)
                    .Select(p => new { p.Id, p.ReorderPoint })
                    .ToListAsync(token)
                    .ConfigureAwait(false);

                var balances = await _erpDb.InventoryBalances
                    .AsNoTracking()
                    .Where(b => b.TenantId == tenantId)
                    .Select(b => new { b.ProductId, b.QtyOnHand })
                    .ToListAsync(token)
                    .ConfigureAwait(false);

                var qtyByProd = balances
                    .GroupBy(b => b.ProductId)
                    .ToDictionary(g => g.Key, g => g.Sum(x => x.QtyOnHand));

                lowStockCount = products.Count(p =>
                    p.ReorderPoint > 0m && qtyByProd.GetValueOrDefault(p.Id, 0m) <= p.ReorderPoint);

                var sold60d = (await _erpDb.SalesOrderItems
                        .AsNoTracking()
                        .Where(i => i.TenantId == tenantId
                            && i.SalesOrder != null
                            && i.SalesOrder.OrderDate >= deadStockCutoff
                            && (i.SalesOrder.Status == SalesOrderStatuses.Confirmed || i.SalesOrder.Status == SalesOrderStatuses.Completed))
                        .Select(i => i.ProductId)
                        .Distinct()
                        .ToListAsync(token)
                        .ConfigureAwait(false))
                    .ToHashSet();

                deadStockCount = qtyByProd.Count(kv => kv.Value > 0m && !sold60d.Contains(kv.Key));
            }

            return true;
        }, ct).ConfigureAwait(false);

        var activeAnomalies = await _anomalyQuery.GetActiveAnomaliesAsync(tenantId, role, ct).ConfigureAwait(false);
        var pendingProposalsResult = await _approvalWorkflow.ListProposalsAsync(
            new ApprovalListFilter(Status: ActionProposalStatuses.PendingApproval),
            ct).ConfigureAwait(false);

        var pendingCount = pendingProposalsResult.IsSuccess && pendingProposalsResult.Value is not null
            ? pendingProposalsResult.Value.Count
            : 0;

        return Result<DashboardSummaryDto>.Success(new DashboardSummaryDto(
            tenantId,
            role,
            tenant.CurrencyCode,
            revenue30d,
            ordersCount30d,
            lowStockCount,
            deadStockCount,
            overdueInvoicesCount,
            overdueAmount,
            expiringContractsCount,
            activeAnomalies.Count,
            pendingCount,
            activeAnomalies.Take(5).ToList()));
    }
}

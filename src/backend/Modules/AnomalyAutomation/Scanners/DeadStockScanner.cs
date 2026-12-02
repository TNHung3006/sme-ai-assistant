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
/// Flags products with positive stock and zero sales within the configured lookback window (default 60 days).
/// </summary>
public sealed class DeadStockScanner : IAnomalyScanner
{
    private readonly ErpDbContext _erpDb;

    public DeadStockScanner(ErpDbContext erpDb)
    {
        ArgumentNullException.ThrowIfNull(erpDb);
        _erpDb = erpDb;
    }

    public string RuleCode => AnomalyRuleCodes.DeadStock;

    public async Task<IReadOnlyList<ScannedAnomalyCandidate>> ScanAsync(
        AnomalyScanContext context,
        CancellationToken ct = default)
    {
        var lookbackDays = context.Rule.ThresholdValue >= 1m
            ? (int)Math.Round(context.Rule.ThresholdValue, MidpointRounding.AwayFromZero)
            : Math.Max(1, ScannerTimeHelper.ReadConfigInt(context.Rule.ConfigJson, "lookbackDays", 60));

        var cutoff = context.LocalToday.AddDays(-lookbackDays);

        var balances = await _erpDb.InventoryBalances
            .AsNoTracking()
            .Include(b => b.Product)
            .Where(b => b.TenantId == context.TenantId && b.QtyOnHand > 0m && b.Product != null && b.Product.IsActive)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (balances.Count == 0)
        {
            return [];
        }

        var recentlySoldIds = (await _erpDb.SalesOrderItems
                .AsNoTracking()
                .Where(i => i.TenantId == context.TenantId
                    && i.SalesOrder != null
                    && i.SalesOrder.OrderDate >= cutoff
                    && i.SalesOrder.OrderDate <= context.LocalToday
                    && (i.SalesOrder.Status == SalesOrderStatuses.Confirmed || i.SalesOrder.Status == SalesOrderStatuses.Completed))
                .Select(i => i.ProductId)
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToHashSet();

        var roles = ScannerTimeHelper.SplitRoles(context.Rule.VisibleRoles);
        if (roles.Count == 0)
        {
            roles = [WorkspaceRoles.Owner, WorkspaceRoles.WarehouseManager];
        }

        var monthToken = context.LocalToday.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var candidates = new List<ScannedAnomalyCandidate>();

        foreach (var group in balances.GroupBy(b => b.ProductId))
        {
            if (recentlySoldIds.Contains(group.Key))
            {
                continue;
            }

            var product = group.First().Product!;
            var totalQtyOnHand = group.Sum(x => x.QtyOnHand);
            if (totalQtyOnHand <= 0m)
            {
                continue;
            }

            var stockValue = Math.Round(totalQtyOnHand * product.CostPrice, 2);
            var dedupKey = $"{AnomalyRuleCodes.DeadStock}:{product.Id:D}:{monthToken}";
            var title = $"Hàng tồn chậm ({lookbackDays} ngày): {product.Sku} - {product.Name}";
            var description =
                $"Sản phẩm {product.Sku} ({product.Name}) còn tồn {totalQtyOnHand:N0} {product.Unit} " +
                $"nhưng không phát sinh đơn bán nào trong {lookbackDays} ngày qua (từ {cutoff:dd/MM/yyyy}). " +
                $"Đề xuất xuất báo cáo hàng tồn chậm để xem xét xả hàng.";

            var reportPayload = JsonSerializer.Serialize(new
            {
                reportType = "dead_stock",
                format = "xlsx",
                lookbackDays,
                productId = product.Id,
                sku = product.Sku,
                toEmail = string.IsNullOrWhiteSpace(context.ReplyToEmail) ? null : context.ReplyToEmail,
                subject = $"[{context.TenantName}] Báo cáo hàng tồn chậm {lookbackDays} ngày - {product.Sku}",
                body = description
            });

            var draftProposal = new CreateProposalRequest(
                context.TenantId,
                ActionTypes.GenerateAndSendReport,
                $"Báo cáo hàng tồn chậm {product.Sku} ({monthToken})",
                description,
                reportPayload,
                "AnomalyScanner");

            var metadataJson = JsonSerializer.Serialize(new
            {
                productId = product.Id,
                sku = product.Sku,
                productName = product.Name,
                qtyOnHand = totalQtyOnHand,
                stockValue,
                lookbackDays,
                month = monthToken
            });

            candidates.Add(new ScannedAnomalyCandidate(
                AnomalyRuleCodes.DeadStock,
                dedupKey,
                AnomalySeverity.Info,
                title,
                description,
                roles,
                ActionTypes.GenerateAndSendReport,
                "Product",
                product.Id,
                metadataJson,
                draftProposal));
        }

        return candidates;
    }
}

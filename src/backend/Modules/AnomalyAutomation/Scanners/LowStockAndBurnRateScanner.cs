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
/// Scans active products for reorder-point breaches or burn-rate stockout risk
/// and deterministically drafts CreatePurchaseRequest proposals targeting 30-day supply.
/// </summary>
public sealed class LowStockAndBurnRateScanner : IAnomalyScanner
{
    private readonly ErpDbContext _erpDb;

    public LowStockAndBurnRateScanner(ErpDbContext erpDb)
    {
        ArgumentNullException.ThrowIfNull(erpDb);
        _erpDb = erpDb;
    }

    public string RuleCode => AnomalyRuleCodes.LowStock;

    public async Task<IReadOnlyList<ScannedAnomalyCandidate>> ScanAsync(
        AnomalyScanContext context,
        CancellationToken ct = default)
    {
        var lookbackDays = Math.Max(1, ScannerTimeHelper.ReadConfigInt(context.Rule.ConfigJson, "salesLookbackDays", 14));
        var targetSupplyDays = Math.Max(1, ScannerTimeHelper.ReadConfigInt(context.Rule.ConfigJson, "targetSupplyDays", 30));
        var thresholdMultiplier = context.Rule.ThresholdValue > 0m ? context.Rule.ThresholdValue : 1m;
        var salesCutoff = context.LocalToday.AddDays(-lookbackDays);

        var products = await _erpDb.Products
            .AsNoTracking()
            .Where(p => p.TenantId == context.TenantId && p.IsActive)
            .OrderBy(p => p.Sku)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (products.Count == 0)
        {
            return [];
        }

        var balances = await _erpDb.InventoryBalances
            .AsNoTracking()
            .Where(b => b.TenantId == context.TenantId)
            .Select(b => new { b.ProductId, b.WarehouseId, b.QtyOnHand })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var qtyByProduct = balances
            .GroupBy(b => b.ProductId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.QtyOnHand));

        var primaryWarehouseIdByProduct = balances
            .GroupBy(b => b.ProductId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.QtyOnHand).First().WarehouseId);

        var defaultWarehouseId = await _erpDb.Warehouses
            .AsNoTracking()
            .Where(w => w.TenantId == context.TenantId)
            .OrderByDescending(w => w.IsDefault)
            .ThenBy(w => w.CreatedAt)
            .Select(w => (Guid?)w.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var defaultSupplierId = await _erpDb.Suppliers
            .AsNoTracking()
            .Where(s => s.TenantId == context.TenantId)
            .OrderBy(s => s.CreatedAt)
            .Select(s => (Guid?)s.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var recentSalesByProduct = (await _erpDb.SalesOrderItems
                .AsNoTracking()
                .Where(i => i.TenantId == context.TenantId
                    && i.SalesOrder != null
                    && i.SalesOrder.OrderDate >= salesCutoff
                    && i.SalesOrder.OrderDate <= context.LocalToday
                    && (i.SalesOrder.Status == SalesOrderStatuses.Confirmed || i.SalesOrder.Status == SalesOrderStatuses.Completed))
                .Select(i => new { i.ProductId, i.Qty })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .GroupBy(x => x.ProductId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Qty));

        var roles = ScannerTimeHelper.SplitRoles(context.Rule.VisibleRoles);
        if (roles.Count == 0)
        {
            roles = [WorkspaceRoles.Owner, WorkspaceRoles.WarehouseManager];
        }

        var isoWeek = ScannerTimeHelper.FormatIsoWeekToken(context.LocalToday);
        var candidates = new List<ScannedAnomalyCandidate>();

        foreach (var product in products)
        {
            var hasBalanceRow = qtyByProduct.TryGetValue(product.Id, out var qtyOnHand);
            if (!hasBalanceRow)
            {
                qtyOnHand = 0m;
            }

            var totalSold14d = recentSalesByProduct.GetValueOrDefault(product.Id, 0m);
            var avgDailySales = totalSold14d / lookbackDays;

            var effectiveReorderPoint = product.ReorderPoint * thresholdMultiplier;
            var isBelowReorder = product.ReorderPoint > 0m && qtyOnHand <= effectiveReorderPoint;
            var isBurnRateRisk = avgDailySales > 0m &&
                                 product.LeadTimeDays > 0 &&
                                 (qtyOnHand / avgDailySales) < product.LeadTimeDays;

            if (!isBelowReorder && !isBurnRateRisk)
            {
                continue;
            }

            var reorderTarget = (product.ReorderPoint * 2m) - qtyOnHand;
            var burnTarget = Math.Ceiling((avgDailySales * targetSupplyDays) - qtyOnHand);
            var restockQty = Math.Max(reorderTarget, burnTarget);
            if (restockQty <= 0m)
            {
                continue;
            }

            var coverageDays = avgDailySales > 0m ? Math.Round(qtyOnHand / avgDailySales, 1) : (decimal?)null;
            var severity = qtyOnHand <= 0m || (coverageDays.HasValue && coverageDays.Value <= 3m)
                ? AnomalySeverity.Critical
                : AnomalySeverity.Warning;

            var dedupKey = $"{AnomalyRuleCodes.LowStock}:{product.Id:D}:{isoWeek}";
            var title = $"Tồn kho thấp: {product.Sku} - {product.Name}";
            var reasonDetail = isBurnRateRisk && coverageDays.HasValue
                ? $"Tồn hiện tại {qtyOnHand:N0} {product.Unit} (đủ dùng ~{coverageDays.Value:N1} ngày < thời gian giao hàng {product.LeadTimeDays} ngày, bán TB {avgDailySales:N2}/ngày)."
                : $"Tồn hiện tại {qtyOnHand:N0} {product.Unit} <= điểm đặt hàng lại {product.ReorderPoint:N0} {product.Unit}.";

            var description = $"{reasonDetail} Đề xuất nhập bổ sung {restockQty:N0} {product.Unit} (đủ dùng {targetSupplyDays} ngày).";

            var targetWarehouseId = defaultWarehouseId ??
                                    (primaryWarehouseIdByProduct.TryGetValue(product.Id, out var pwId) ? pwId : (Guid?)null);

            CreateProposalRequest? draftProposal = null;
            if (targetWarehouseId.HasValue)
            {
                var prPayload = JsonSerializer.Serialize(new
                {
                    warehouseId = targetWarehouseId.Value,
                    supplierId = defaultSupplierId,
                    reason = description,
                    estimatedAmount = Math.Round(restockQty * product.CostPrice, 2),
                    items = new[]
                    {
                        new
                        {
                            productId = product.Id,
                            sku = product.Sku,
                            productName = product.Name,
                            qtyRequested = restockQty,
                            unitCost = product.CostPrice,
                            lineTotal = Math.Round(restockQty * product.CostPrice, 2)
                        }
                    }
                });

                draftProposal = new CreateProposalRequest(
                    context.TenantId,
                    ActionTypes.CreatePurchaseRequest,
                    $"Đề xuất mua bổ sung {product.Sku} ({restockQty:N0} {product.Unit})",
                    description,
                    prPayload,
                    "AnomalyScanner");
            }

            var metadataJson = JsonSerializer.Serialize(new
            {
                productId = product.Id,
                sku = product.Sku,
                productName = product.Name,
                qtyOnHand,
                reorderPoint = product.ReorderPoint,
                leadTimeDays = product.LeadTimeDays,
                avgDailySales14d = Math.Round(avgDailySales, 3),
                coverageDays,
                recommendedRestockQty = restockQty,
                isoWeek
            });

            candidates.Add(new ScannedAnomalyCandidate(
                AnomalyRuleCodes.LowStock,
                dedupKey,
                severity,
                title,
                description,
                roles,
                ActionTypes.CreatePurchaseRequest,
                "Product",
                product.Id,
                metadataJson,
                draftProposal));
        }

        return candidates;
    }
}

using System.Text;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.AiAgent.Sql;

public static class AnalyticalViewNames
{
    public const string VwRevenueDaily = "vw_revenue_daily";
    public const string VwProfitMargin = "vw_profit_margin";
    public const string VwInventoryHealth = "vw_inventory_health";
    public const string VwStockMovements = "vw_stock_movements";
    public const string VwProductVelocity = "vw_product_velocity";
    public const string VwArAging = "vw_ar_aging";
    public const string VwContractsStatus = "vw_contracts_status";
    public const string VwSalesByRep = "vw_sales_by_rep";
    public const string VwMySalesOrders = "vw_my_sales_orders";
    public const string VwProductCatalogStock = "vw_product_catalog_stock";

    public static readonly IReadOnlyList<string> All =
    [
        VwRevenueDaily,
        VwProfitMargin,
        VwInventoryHealth,
        VwStockMovements,
        VwProductVelocity,
        VwArAging,
        VwContractsStatus,
        VwSalesByRep,
        VwMySalesOrders,
        VwProductCatalogStock
    ];
}

public interface ISemanticViewRegistry
{
    IReadOnlySet<string> GetAllowedViews(string workspaceRole);
    string GetDbReadOnlyRole(string workspaceRole);
    string BuildPromptSchemaForRole(string workspaceRole);
}

/// <summary>
/// Provides role-scoped analytical view allowlists, PostgreSQL read-only DB role mapping,
/// and Vietnamese semantic prompt schemas without exposing unauthorized views or base tables.
/// </summary>
public sealed class SemanticViewRegistry : ISemanticViewRegistry
{
    private static readonly IReadOnlySet<string> EmptyViews =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlySet<string> OwnerViews =
        new HashSet<string>(AnalyticalViewNames.All, StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlySet<string> AccountantViews =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            AnalyticalViewNames.VwRevenueDaily,
            AnalyticalViewNames.VwProfitMargin,
            AnalyticalViewNames.VwArAging,
            AnalyticalViewNames.VwContractsStatus
        };

    private static readonly IReadOnlySet<string> WarehouseViews =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            AnalyticalViewNames.VwInventoryHealth,
            AnalyticalViewNames.VwStockMovements,
            AnalyticalViewNames.VwProductVelocity
        };

    private static readonly IReadOnlySet<string> SalesViews =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            AnalyticalViewNames.VwMySalesOrders,
            AnalyticalViewNames.VwProductCatalogStock
        };

    private sealed record ViewSchemaSpec(
        string Name,
        string DdlColumns,
        string DescriptionVi,
        string GlossaryTermsVi);

    private static readonly IReadOnlyDictionary<string, ViewSchemaSpec> ViewSpecs =
        new Dictionary<string, ViewSchemaSpec>(StringComparer.OrdinalIgnoreCase)
        {
            [AnalyticalViewNames.VwRevenueDaily] = new(
                AnalyticalViewNames.VwRevenueDaily,
                "order_date DATE, order_count BIGINT, gross_subtotal NUMERIC, discount_amount NUMERIC, tax_amount NUMERIC, total_revenue NUMERIC, avg_order_value NUMERIC",
                "Doanh thu và số đơn hàng theo ngày (chỉ tính đơn Confirmed/Completed).",
                "doanh thu theo ngày -> total_revenue; số đơn hàng -> order_count; giá trị trung bình đơn -> avg_order_value; chiết khấu -> discount_amount; thuế -> tax_amount"),

            [AnalyticalViewNames.VwProfitMargin] = new(
                AnalyticalViewNames.VwProfitMargin,
                "order_date DATE, product_id UUID, sku TEXT, product_name TEXT, category TEXT, qty_sold NUMERIC, revenue NUMERIC, total_cost NUMERIC, gross_profit NUMERIC, margin_pct NUMERIC",
                "Doanh thu, giá vốn, lợi nhuận gộp và biên lợi nhuận (%) theo ngày và sản phẩm.",
                "lợi nhuận gộp -> gross_profit; giá vốn hàng bán -> total_cost; biên lợi nhuận (%) -> margin_pct; sản lượng bán -> qty_sold; doanh thu theo sản phẩm/danh mục -> revenue"),

            [AnalyticalViewNames.VwInventoryHealth] = new(
                AnalyticalViewNames.VwInventoryHealth,
                "warehouse_id UUID, warehouse_code TEXT, warehouse_name TEXT, product_id UUID, sku TEXT, product_name TEXT, category TEXT, unit TEXT, qty_on_hand NUMERIC, qty_reserved NUMERIC, qty_available NUMERIC, reorder_point NUMERIC, lead_time_days INT, is_low_stock BOOLEAN, stock_status TEXT, is_active BOOLEAN",
                "Tình trạng tồn kho hiện tại theo kho và sản phẩm (tồn thực tế, đã giữ, khả dụng, ngưỡng đặt hàng lại).",
                "tồn kho thực tế -> qty_on_hand; hàng đang giữ -> qty_reserved; tồn khả dụng -> qty_available; dưới ngưỡng tối thiểu -> is_low_stock = true hoặc stock_status IN ('LowStock', 'OutOfStock'); thời gian giao hàng NCC -> lead_time_days"),

            [AnalyticalViewNames.VwStockMovements] = new(
                AnalyticalViewNames.VwStockMovements,
                "transaction_id UUID, occurred_at TIMESTAMPTZ, warehouse_id UUID, warehouse_code TEXT, warehouse_name TEXT, product_id UUID, sku TEXT, product_name TEXT, unit TEXT, txn_type TEXT, qty_delta NUMERIC, ref_type TEXT, ref_id UUID",
                "Lịch sử biến động nhập/xuất/điều chỉnh kho (txn_type: IN, OUT, ADJUST; ref_type: SalesOrder, GoodsReceipt, ManualAdjust, ExternalSync).",
                "nhập kho -> txn_type = 'IN'; xuất kho -> txn_type = 'OUT'; điều chỉnh kiểm kê -> txn_type = 'ADJUST'; biến động số lượng -> qty_delta"),

            [AnalyticalViewNames.VwProductVelocity] = new(
                AnalyticalViewNames.VwProductVelocity,
                "product_id UUID, sku TEXT, product_name TEXT, category TEXT, unit TEXT, qty_available NUMERIC, qty_sold_14d NUMERIC, qty_sold_30d NUMERIC, qty_sold_60d NUMERIC, avg_daily_sales_14d NUMERIC, estimated_days_remaining NUMERIC, last_sold_date DATE, reorder_point NUMERIC, lead_time_days INT",
                "Tốc độ bán hàng 14/30/60 ngày, số ngày bán dự kiến còn lại và hàng tồn chậm.",
                "tốc độ bán bình quân 14 ngày -> avg_daily_sales_14d; số ngày tồn còn lại -> estimated_days_remaining; hàng tồn chậm (dead stock) -> qty_available > 0 AND qty_sold_60d = 0; bán chạy -> ORDER BY qty_sold_30d DESC"),

            [AnalyticalViewNames.VwArAging] = new(
                AnalyticalViewNames.VwArAging,
                "invoice_id UUID, invoice_no TEXT, customer_id UUID, customer_code TEXT, customer_name TEXT, customer_segment TEXT, issue_date DATE, due_date DATE, status TEXT, total_amount NUMERIC, paid_amount NUMERIC, outstanding_amount NUMERIC, days_overdue INT, aging_bucket TEXT",
                "Tuổi nợ phải thu và hóa đơn chưa thu hết tiền (status: Unpaid, PartiallyPaid, Overdue; aging_bucket: Current, 1-30 days, 31-60 days, 61-90 days, 90+ days).",
                "công nợ phải thu còn lại -> outstanding_amount; số ngày quá hạn -> days_overdue; nhóm tuổi nợ -> aging_bucket; hóa đơn quá hạn -> days_overdue > 0"),

            [AnalyticalViewNames.VwContractsStatus] = new(
                AnalyticalViewNames.VwContractsStatus,
                "contract_id UUID, contract_no TEXT, title TEXT, counterparty_type TEXT, counterparty_name TEXT, counterparty_email TEXT, start_date DATE, end_date DATE, contract_value NUMERIC, status TEXT, days_until_expiry INT, document_id UUID",
                "Danh sách hợp đồng, đối tác, giá trị hợp đồng và số ngày còn lại đến hạn.",
                "hợp đồng sắp hết hạn -> days_until_expiry BETWEEN 0 AND 30; giá trị hợp đồng -> contract_value; đối tác -> counterparty_name"),

            [AnalyticalViewNames.VwSalesByRep] = new(
                AnalyticalViewNames.VwSalesByRep,
                "sales_rep_id UUID, order_date DATE, order_count BIGINT, total_revenue NUMERIC, total_cost NUMERIC, gross_profit NUMERIC",
                "Tổng hợp doanh số, giá vốn và lợi nhuận gộp theo nhân viên bán hàng và ngày.",
                "doanh số theo nhân viên -> GROUP BY sales_rep_id, SUM(total_revenue); lợi nhuận theo nhân viên -> SUM(gross_profit)"),

            [AnalyticalViewNames.VwMySalesOrders] = new(
                AnalyticalViewNames.VwMySalesOrders,
                "order_id UUID, order_no TEXT, order_date DATE, sales_rep_id UUID, customer_id UUID, customer_name TEXT, warehouse_id UUID, warehouse_name TEXT, status TEXT, origin TEXT, subtotal NUMERIC, discount_amount NUMERIC, tax_amount NUMERIC, total_amount NUMERIC",
                "Danh sách đơn bán hàng thuộc phạm vi của chính nhân viên đang đăng nhập.",
                "đơn hàng của tôi -> vw_my_sales_orders; doanh số bán hàng của tôi -> SUM(total_amount); trạng thái đơn -> status (Draft, Confirmed, Completed, Cancelled)"),

            [AnalyticalViewNames.VwProductCatalogStock] = new(
                AnalyticalViewNames.VwProductCatalogStock,
                "product_id UUID, sku TEXT, product_name TEXT, category TEXT, unit TEXT, sale_price NUMERIC, qty_available NUMERIC, is_active BOOLEAN",
                "Danh mục sản phẩm, giá niêm yết bán ra và tổng số lượng tồn kho khả dụng để bán.",
                "giá bán -> sale_price; tồn khả dụng để bán -> qty_available; mã hàng -> sku; tên sản phẩm -> product_name")
        };

    public IReadOnlySet<string> GetAllowedViews(string workspaceRole)
        => workspaceRole switch
        {
            WorkspaceRoles.Owner => OwnerViews,
            WorkspaceRoles.Accountant => AccountantViews,
            WorkspaceRoles.WarehouseManager => WarehouseViews,
            WorkspaceRoles.SalesStaff => SalesViews,
            _ => EmptyViews
        };

    public string GetDbReadOnlyRole(string workspaceRole)
    {
        if (!TryGetDbReadOnlyRole(workspaceRole, out var dbRole))
        {
            throw new ArgumentException($"Unsupported workspace role '{workspaceRole}'.", nameof(workspaceRole));
        }

        return dbRole;
    }

    public static bool TryGetDbReadOnlyRole(string? workspaceRole, out string dbRole)
    {
        dbRole = workspaceRole switch
        {
            WorkspaceRoles.Owner => "ai_ro_owner",
            WorkspaceRoles.Accountant => "ai_ro_accountant",
            WorkspaceRoles.WarehouseManager => "ai_ro_warehouse",
            WorkspaceRoles.SalesStaff => "ai_ro_sales",
            _ => string.Empty
        };

        return dbRole.Length > 0;
    }

    public string BuildPromptSchemaForRole(string workspaceRole)
    {
        var allowedViews = GetAllowedViews(workspaceRole);
        if (allowedViews.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine("### Quy tắc sinh PostgreSQL SELECT (Chỉ đọc)");
        sb.AppendLine("- Chỉ sinh duy nhất 1 câu lệnh bắt đầu bằng SELECT hoặc WITH.");
        sb.AppendLine("- Chỉ truy vấn các SQL View được cấp phép dưới đây; không dùng comment (-- hoặc /* */) và không nối nhiều câu lệnh bằng dấu chấm phẩy.");
        sb.AppendLine("- Dữ liệu đã được cô lập tự động theo doanh nghiệp và vai trò hiện tại ở tầng cơ sở dữ liệu.");
        sb.AppendLine();
        sb.AppendLine("### Lược đồ các Analytical Views được phép truy cập");

        foreach (var viewName in AnalyticalViewNames.All)
        {
            if (!allowedViews.Contains(viewName) || !ViewSpecs.TryGetValue(viewName, out var spec))
            {
                continue;
            }

            sb.AppendLine($"- **{spec.Name}** (`{spec.DdlColumns}`)");
            sb.AppendLine($"  - Mô tả: {spec.DescriptionVi}");
            sb.AppendLine($"  - Từ điển nghiệp vụ: {spec.GlossaryTermsVi}");
        }

        return sb.ToString().TrimEnd();
    }
}

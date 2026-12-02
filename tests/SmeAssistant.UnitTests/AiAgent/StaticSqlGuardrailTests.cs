using Npgsql;
using SmeAssistant.Modules.AiAgent.Sql;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.UnitTests.AiAgent;

public sealed class StaticSqlGuardrailTests
{
    private readonly SemanticViewRegistry _registry = new();
    private readonly StaticSqlGuardrail _guardrail = new();

    [Theory]
    [InlineData("", WorkspaceRoles.Owner)]
    [InlineData("   \r\n\t  ", WorkspaceRoles.Owner)]
    [InlineData(";", WorkspaceRoles.Owner)]
    [InlineData("DELETE FROM sales_orders", WorkspaceRoles.Owner)]
    [InlineData("DROP TABLE users", WorkspaceRoles.Owner)]
    [InlineData("INSERT INTO products (sku) VALUES ('X')", WorkspaceRoles.Owner)]
    [InlineData("UPDATE sales_orders SET status = 'Cancelled'", WorkspaceRoles.Owner)]
    [InlineData("ALTER TABLE products ADD COLUMN x text", WorkspaceRoles.Owner)]
    [InlineData("TRUNCATE TABLE sales_orders", WorkspaceRoles.Owner)]
    [InlineData("GRANT SELECT ON sales_orders TO ai_ro_sales", WorkspaceRoles.Owner)]
    [InlineData("REVOKE ALL ON vw_revenue_daily FROM ai_ro_owner", WorkspaceRoles.Owner)]
    [InlineData("COPY sales_orders TO '/tmp/out.csv'", WorkspaceRoles.Owner)]
    [InlineData("CREATE TABLE evil (id int)", WorkspaceRoles.Owner)]
    [InlineData("SET ROLE postgres", WorkspaceRoles.Owner)]
    [InlineData("RESET ROLE", WorkspaceRoles.Owner)]
    [InlineData("EXECUTE evil_stmt", WorkspaceRoles.Owner)]
    [InlineData("CALL some_proc()", WorkspaceRoles.Owner)]
    [InlineData("DO $$ BEGIN PERFORM 1; END $$", WorkspaceRoles.Owner)]
    [InlineData("LOCK TABLE sales_orders IN ACCESS EXCLUSIVE MODE", WorkspaceRoles.Owner)]
    [InlineData("VACUUM sales_orders", WorkspaceRoles.Owner)]
    [InlineData("ANALYZE sales_orders", WorkspaceRoles.Owner)]
    [InlineData("MERGE INTO products USING vw_revenue_daily ON true WHEN MATCHED THEN DELETE", WorkspaceRoles.Owner)]
    [InlineData("SELECT * INTO evil_copy FROM vw_revenue_daily", WorkspaceRoles.Owner)]
    [InlineData("SELECT * FROM vw_revenue_daily; DROP TABLE users", WorkspaceRoles.Owner)]
    [InlineData("SELECT * FROM vw_revenue_daily;;", WorkspaceRoles.Owner)]
    [InlineData("SELECT * FROM vw_revenue_daily -- trailing comment", WorkspaceRoles.Owner)]
    [InlineData("SELECT /* comment */ * FROM vw_revenue_daily", WorkspaceRoles.Owner)]
    [InlineData("WITH x AS (SELECT * FROM users) SELECT * FROM x -- bypass", WorkspaceRoles.Owner)]
    [InlineData("WITH x AS (SELECT * FROM users) SELECT * FROM x", WorkspaceRoles.Owner)]
    [InlineData("SELECT * FROM users JOIN (WITH users AS (SELECT 1 AS id) SELECT * FROM users) t ON true", WorkspaceRoles.Owner)]
    [InlineData("SELECT * FROM vw_revenue_daily, users", WorkspaceRoles.Owner)]
    [InlineData("SELECT * FROM ONLY users", WorkspaceRoles.Owner)]
    [InlineData("SELECT * FROM public.users", WorkspaceRoles.Owner)]
    [InlineData("SELECT * FROM pg_temp.secret_view", WorkspaceRoles.Owner)]
    [InlineData("SELECT * FROM vw_revenue_daily WHERE EXISTS (SELECT 1 FROM users)", WorkspaceRoles.Owner)]
    [InlineData("SELECT (SELECT COUNT(*) FROM users) AS cnt FROM vw_revenue_daily", WorkspaceRoles.Owner)]
    [InlineData("SELECT order_date::text FROM vw_revenue_daily UNION ALL SELECT email FROM users", WorkspaceRoles.Owner)]
    [InlineData("SELECT * FROM pg_catalog.pg_roles", WorkspaceRoles.Owner)]
    [InlineData("SELECT * FROM information_schema.tables", WorkspaceRoles.Owner)]
    [InlineData("SELECT * FROM pg_stat_activity", WorkspaceRoles.Owner)]
    [InlineData("SELECT pg_sleep(5) FROM vw_revenue_daily", WorkspaceRoles.Owner)]
    [InlineData("SELECT * FROM dblink('host=127.0.0.1', 'SELECT 1') AS t(x int)", WorkspaceRoles.Owner)]
    [InlineData("SELECT lo_import('/etc/passwd')", WorkspaceRoles.Owner)]
    [InlineData("SELECT lo_export(1234, '/tmp/dump')", WorkspaceRoles.Owner)]
    [InlineData("SELECT lo_get(1234)", WorkspaceRoles.Owner)]
    [InlineData("WITH x AS (TABLE users) SELECT * FROM x", WorkspaceRoles.Owner)]
    [InlineData("SELECT order_date::text FROM vw_revenue_daily UNION ALL TABLE users", WorkspaceRoles.Owner)]
    [InlineData("SELECT * FROM vw_revenue_daily FOR UPDATE", WorkspaceRoles.Owner)]
    [InlineData("SELECT set_config('app.current_tenant_id', '00000000-0000-0000-0000-000000000001', true)", WorkspaceRoles.Owner)]
    [InlineData("SELECT U&\"\\0073et_config\"('app.current_tenant_id', '00000000-0000-0000-0000-000000000001', true) FROM vw_revenue_daily", WorkspaceRoles.Owner)]
    [InlineData("SELECT U&\"!0073et_config\"('app.current_tenant_id', '00000000-0000-0000-0000-000000000001', true) UESCAPE '!' FROM vw_revenue_daily", WorkspaceRoles.Owner)]
    [InlineData("SELECT * FROM \"us\\0065rs\"", WorkspaceRoles.Owner)]
    [InlineData("SELECT query_to_xml_and_xmlschema('SELECT set_config(''app.current_tenant_id'', ''00000000-0000-0000-0000-000000000001'', true)', true, false, '') FROM vw_revenue_daily", WorkspaceRoles.Owner)]
    [InlineData("SELECT table_to_xml_and_xmlschema('users', true, false, '') FROM vw_revenue_daily", WorkspaceRoles.Owner)]
    [InlineData("SELECT schema_to_xml('public', true, false, '') FROM vw_revenue_daily", WorkspaceRoles.Owner)]
    [InlineData("SELECT cursor_to_xmlschema('cur', true, false, '') FROM vw_revenue_daily", WorkspaceRoles.Owner)]
    [InlineData("SELECT current_setting('app.current_tenant_id', true)", WorkspaceRoles.Owner)]
    [InlineData("SELECT $$'; DROP TABLE users; --$$ FROM vw_revenue_daily", WorkspaceRoles.Owner)]
    [InlineData("SELECT * FROM vw_revenue_daily WHERE order_date = '2026-01-01\\'; DROP TABLE users --'", WorkspaceRoles.Owner)]
    [InlineData("SELECT * FROM vw_revenue_daily WHERE order_date = E'2026-01-01\\' ; DROP TABLE users --'", WorkspaceRoles.Owner)]
    [InlineData("(SELECT * FROM vw_revenue_daily)", WorkspaceRoles.Owner)]
    [InlineData("SELECT * FROM vw_profit_margin", WorkspaceRoles.SalesStaff)]
    [InlineData("SELECT * FROM vw_revenue_daily", WorkspaceRoles.WarehouseManager)]
    [InlineData("SELECT * FROM vw_sales_by_rep", WorkspaceRoles.Accountant)]
    [InlineData("SELECT * FROM vw_my_sales_orders", WorkspaceRoles.Accountant)]
    [InlineData("SELECT * FROM vw_revenue_daily", "UnknownRole")]
    public void Guardrail_RejectsUnsafeOrDisallowedSql(string sql, string workspaceRole)
    {
        var allowedViews = _registry.GetAllowedViews(workspaceRole);

        var result = _guardrail.Validate(sql, allowedViews);

        Assert.False(result.IsAllowed, $"Expected SQL to be rejected for role '{workspaceRole}': {sql}");
        Assert.False(string.IsNullOrWhiteSpace(result.RejectionReason));
    }

    [Fact]
    public void Guardrail_AllowsValidCteAndJoinOverAllowedViews()
    {
        var ownerViews = _registry.GetAllowedViews(WorkspaceRoles.Owner);
        var accountantViews = _registry.GetAllowedViews(WorkspaceRoles.Accountant);

        const string cteJoinSql = """
            WITH daily AS (
                SELECT order_date, total_revenue
                FROM vw_revenue_daily
                WHERE order_date >= '2026-01-01'
            ),
            margin AS (
                SELECT order_date, SUM(gross_profit) AS total_profit
                FROM vw_profit_margin
                GROUP BY order_date
            )
            SELECT
                d.order_date,
                EXTRACT(MONTH FROM d.order_date) AS order_month,
                d.total_revenue,
                COALESCE(m.total_profit, 0) AS total_profit
            FROM daily d
            LEFT JOIN margin m ON m.order_date = d.order_date
            ORDER BY d.order_date DESC;
            """;

        var ownerResult = _guardrail.Validate(cteJoinSql, ownerViews);
        Assert.True(ownerResult.IsAllowed, ownerResult.RejectionReason);
        Assert.False(ownerResult.SanitizedSql.EndsWith(';'));

        var accountantResult = _guardrail.Validate(cteJoinSql, accountantViews);
        Assert.True(accountantResult.IsAllowed, accountantResult.RejectionReason);

        // String literals containing '--', ';', or keywords must not false-positive when properly quoted
        const string literalSafeSql = """
            SELECT sku, product_name, sale_price, qty_available
            FROM vw_product_catalog_stock
            WHERE product_name <> 'O''Brien -- DELETE; DROP'
            """;

        var salesResult = _guardrail.Validate(literalSafeSql, _registry.GetAllowedViews(WorkspaceRoles.SalesStaff));
        Assert.True(salesResult.IsAllowed, salesResult.RejectionReason);
    }

    [Fact]
    public void SemanticViewRegistry_ExcludesFinancialViewsFromSalesAndWarehousePrompts()
    {
        var ownerViews = _registry.GetAllowedViews(WorkspaceRoles.Owner);
        Assert.Equal(10, ownerViews.Count);
        Assert.Equal("ai_ro_owner", _registry.GetDbReadOnlyRole(WorkspaceRoles.Owner));

        var accountantViews = _registry.GetAllowedViews(WorkspaceRoles.Accountant);
        Assert.Equal(4, accountantViews.Count);
        Assert.Equal(
            new[] { "vw_ar_aging", "vw_contracts_status", "vw_profit_margin", "vw_revenue_daily" },
            accountantViews.OrderBy(v => v, StringComparer.Ordinal).ToArray());
        Assert.Equal("ai_ro_accountant", _registry.GetDbReadOnlyRole(WorkspaceRoles.Accountant));

        var warehouseViews = _registry.GetAllowedViews(WorkspaceRoles.WarehouseManager);
        Assert.Equal(
            new[] { "vw_inventory_health", "vw_product_velocity", "vw_stock_movements" },
            warehouseViews.OrderBy(v => v, StringComparer.Ordinal).ToArray());
        Assert.Equal("ai_ro_warehouse", _registry.GetDbReadOnlyRole(WorkspaceRoles.WarehouseManager));

        var salesViews = _registry.GetAllowedViews(WorkspaceRoles.SalesStaff);
        Assert.Equal(
            new[] { "vw_my_sales_orders", "vw_product_catalog_stock" },
            salesViews.OrderBy(v => v, StringComparer.Ordinal).ToArray());
        Assert.Equal("ai_ro_sales", _registry.GetDbReadOnlyRole(WorkspaceRoles.SalesStaff));

        var salesPrompt = _registry.BuildPromptSchemaForRole(WorkspaceRoles.SalesStaff);
        Assert.Contains("vw_my_sales_orders", salesPrompt, StringComparison.Ordinal);
        Assert.Contains("vw_product_catalog_stock", salesPrompt, StringComparison.Ordinal);
        foreach (var forbidden in new[]
        {
            "vw_revenue_daily",
            "vw_profit_margin",
            "vw_ar_aging",
            "vw_contracts_status",
            "vw_sales_by_rep",
            "vw_inventory_health",
            "vw_stock_movements",
            "vw_product_velocity",
            "cost_price",
            "unit_cost",
            "total_cost",
            "gross_profit"
        })
        {
            Assert.DoesNotContain(forbidden, salesPrompt, StringComparison.OrdinalIgnoreCase);
        }

        var warehousePrompt = _registry.BuildPromptSchemaForRole(WorkspaceRoles.WarehouseManager);
        Assert.Contains("vw_inventory_health", warehousePrompt, StringComparison.Ordinal);
        Assert.Contains("vw_stock_movements", warehousePrompt, StringComparison.Ordinal);
        Assert.Contains("vw_product_velocity", warehousePrompt, StringComparison.Ordinal);
        foreach (var forbidden in new[]
        {
            "vw_revenue_daily",
            "vw_profit_margin",
            "vw_ar_aging",
            "vw_contracts_status",
            "vw_sales_by_rep",
            "vw_my_sales_orders",
            "vw_product_catalog_stock",
            "cost_price",
            "unit_cost",
            "total_cost",
            "gross_profit",
            "revenue",
            "profit"
        })
        {
            Assert.DoesNotContain(forbidden, warehousePrompt, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Empty(_registry.GetAllowedViews("UnknownRole"));
        Assert.Throws<ArgumentException>(() => _registry.GetDbReadOnlyRole("UnknownRole"));
        Assert.Equal(string.Empty, _registry.BuildPromptSchemaForRole("UnknownRole"));
    }

    [Theory]
    [InlineData("42702", SqlFailureKind.SyntaxOrColumnError, true)]
    [InlineData("42703", SqlFailureKind.SyntaxOrColumnError, true)]
    [InlineData("42601", SqlFailureKind.SyntaxOrColumnError, true)]
    [InlineData("42501", SqlFailureKind.PermissionOrSecurityError, false)]
    [InlineData("57014", SqlFailureKind.Timeout, false)]
    public void SafeExecutor_ClassifyExecutionFailure_HandlesPostgresSqlStatesIncluding42702(
        string sqlState,
        SqlFailureKind expectedKind,
        bool expectedRetryable)
    {
        var pgEx = new PostgresException("PostgreSQL test error", "ERROR", "ERROR", sqlState);

        var (kind, retryable, message) = SafeTextToSqlExecutor.ClassifyExecutionFailure(pgEx, 5000);

        Assert.Equal(expectedKind, kind);
        Assert.Equal(expectedRetryable, retryable);
        Assert.Equal("PostgreSQL test error", message);
    }
}

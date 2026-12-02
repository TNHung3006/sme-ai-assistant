using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using SmeAssistant.Modules.AiAgent.Domain;
using SmeAssistant.Modules.AiAgent.Persistence;
using SmeAssistant.Modules.AiAgent.Sql;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Contracts;
using SmeAssistant.Modules.IdentityTenancy.Domain;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Persistence;
using SmeAssistant.SharedKernel.Tenancy;
using Testcontainers.PostgreSql;

namespace SmeAssistant.IntegrationTests.AiAgent;

public sealed class TextToSqlSecurityTests
{
    private static readonly JsonSerializerOptions JsonWebOptions = new(JsonSerializerDefaults.Web);

    private static string GetRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "backend", "SmeAssistant.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing src/backend/SmeAssistant.sln.");
    }

    [Fact]
    public void AnalyticalViewsSql_EnforcesSecurityBarrierOwnerAndFourRoleGrantsWithZeroBaseTableAccess()
    {
        var root = GetRepoRoot();
        var viewsScriptPath = Path.Combine(root, "database", "scripts", "03_analytical_views.sql");
        var rlsScriptPath = Path.Combine(root, "database", "scripts", "02_rls_policies.sql");

        Assert.True(File.Exists(viewsScriptPath), $"Missing analytical views script at {viewsScriptPath}");
        Assert.True(File.Exists(rlsScriptPath), $"Missing RLS policies script at {rlsScriptPath}");

        var viewsSql = File.ReadAllText(viewsScriptPath);
        var rlsSql = File.ReadAllText(rlsScriptPath);

        var allViews = new[]
        {
            "vw_revenue_daily",
            "vw_profit_margin",
            "vw_inventory_health",
            "vw_stock_movements",
            "vw_product_velocity",
            "vw_ar_aging",
            "vw_contracts_status",
            "vw_sales_by_rep",
            "vw_my_sales_orders",
            "vw_product_catalog_stock"
        };

        foreach (var view in allViews)
        {
            Assert.Matches(
                new Regex($@"CREATE\s+OR\s+REPLACE\s+VIEW\s+{view}\s+WITH\s*\([^)]*security_invoker\s*=\s*false[^)]*security_barrier\s*=\s*true[^)]*\)", RegexOptions.IgnoreCase | RegexOptions.Singleline),
                viewsSql);
            Assert.Matches(
                new Regex($@"ALTER\s+VIEW\s+{view}\s+OWNER\s+TO\s+analytics_view_owner\s*;", RegexOptions.IgnoreCase),
                viewsSql);
        }

        // Base table SELECT granted strictly to analytics_view_owner
        var erpBaseTables = new[]
        {
            "sales_orders",
            "sales_order_items",
            "products",
            "warehouses",
            "inventory_balances",
            "inventory_transactions",
            "customers",
            "suppliers",
            "invoices",
            "contracts"
        };

        foreach (var table in erpBaseTables)
        {
            Assert.Contains(table, viewsSql, StringComparison.Ordinal);
            Assert.DoesNotMatch(
                new Regex($@"GRANT\s+[^;]*\b{table}\b[^;]*TO\s+[^;]*(ai_connector|ai_ro_owner|ai_ro_accountant|ai_ro_warehouse|ai_ro_sales)", RegexOptions.IgnoreCase),
                viewsSql);
        }

        Assert.Matches(new Regex(@"GRANT\s+SELECT\s+ON\s+[^;]+TO\s+analytics_view_owner\s*;", RegexOptions.IgnoreCase | RegexOptions.Singleline), viewsSql);
        Assert.Matches(new Regex(@"REVOKE\s+ALL\s+ON\s+[^;]+FROM\s+PUBLIC\s*,\s*ai_connector\s*,\s*ai_ro_owner\s*,\s*ai_ro_accountant\s*,\s*ai_ro_warehouse\s*,\s*ai_ro_sales\s*;", RegexOptions.IgnoreCase | RegexOptions.Singleline), viewsSql);

        // Sales view hard filter & sensitive column omission checks
        Assert.Contains("NULLIF(current_setting('app.current_user_id', true), '')::uuid", viewsSql, StringComparison.OrdinalIgnoreCase);

        // Verify ai_query_logs FORCE RLS in 02_rls_policies.sql
        Assert.Matches(new Regex(@"ALTER\s+TABLE\s+ai_query_logs\s+ENABLE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), rlsSql);
        Assert.Matches(new Regex(@"ALTER\s+TABLE\s+ai_query_logs\s+FORCE\s+ROW\s+LEVEL\s+SECURITY\s*;", RegexOptions.IgnoreCase), rlsSql);
        Assert.Matches(new Regex(@"GRANT\s+SELECT,\s*INSERT,\s*UPDATE,\s*DELETE\s+ON\s+ai_query_logs\s+TO\s+app_rw_role\s*;", RegexOptions.IgnoreCase), rlsSql);
        Assert.Matches(new Regex(@"REVOKE\s+ALL\s+ON\s+ai_query_logs\s+FROM\s+ai_connector,\s*ai_ro_owner,\s*ai_ro_accountant,\s*ai_ro_warehouse,\s*ai_ro_sales\s*;", RegexOptions.IgnoreCase), rlsSql);
    }

    [Fact]
    public async Task SafeExecutor_EnforcesLimit200_RoleIsolation_TenantIsolation_AndLogsToAiQueryLogs()
    {
        await using var app = new SqlSecurityTestFactory();
        await app.InitializeAsync();

        var tenantA = await app.BootstrapTenantWithAllRolesAsync("SQL Alpha", "sql-alpha");
        var tenantB = await app.BootstrapTenantWithAllRolesAsync("SQL Beta", "sql-beta");

        await SeedErpDatasetAsync(app, tenantA, tenantB);

        // 1. Owner Tenant A: LIMIT 99999 gets capped to 200 and WasTruncated == true
        using (var scope = app.Services.CreateScope())
        {
            var tenantCtx = (MutableTenantContext)scope.ServiceProvider.GetRequiredService<ITenantContext>();
            tenantCtx.SetContext(tenantA.TenantId, tenantA.OwnerUserId, WorkspaceRoles.Owner);
            var executor = scope.ServiceProvider.GetRequiredService<ISafeTextToSqlExecutor>();

            var limitResult = await executor.ExecuteAsync(
                "Xem 99999 lịch sử xuất nhập kho",
                "SELECT transaction_id, sku, txn_type, qty_delta FROM vw_stock_movements ORDER BY occurred_at DESC LIMIT 99999;");

            Assert.Equal(AiQueryLogStatuses.Succeeded, limitResult.Status);
            Assert.Equal(200, limitResult.RowCount);
            Assert.Equal(200, limitResult.Rows.Count);
            Assert.True(limitResult.WasTruncated);
            Assert.False(limitResult.IsRetryableSyntaxError);
            Assert.Equal(
                "SELECT * FROM (SELECT transaction_id, sku, txn_type, qty_delta FROM vw_stock_movements ORDER BY occurred_at DESC LIMIT 99999) AS _sme_q LIMIT 200",
                limitResult.ExecutedSql);
            Assert.All(limitResult.Rows, r => Assert.StartsWith("A-", r["sku"]?.ToString(), StringComparison.Ordinal));

            // Revenue, profit margin, sales by rep, AR aging, and contracts views scoped strictly to Tenant A
            var revResult = await executor.ExecuteAsync(
                "Tổng doanh thu của công ty",
                "SELECT order_date, order_count, total_revenue FROM vw_revenue_daily");
            Assert.Equal(AiQueryLogStatuses.Succeeded, revResult.Status);
            Assert.Single(revResult.Rows);
            Assert.Equal(2L, Convert.ToInt64(revResult.Rows[0]["order_count"]));
            Assert.Equal(450_000m, Convert.ToDecimal(revResult.Rows[0]["total_revenue"]));

            var marginResult = await executor.ExecuteAsync(
                "Biên lợi nhuận theo sản phẩm",
                "SELECT sku, qty_sold, revenue, total_cost, gross_profit, margin_pct FROM vw_profit_margin");
            Assert.Equal(AiQueryLogStatuses.Succeeded, marginResult.Status);
            var marginRow = Assert.Single(marginResult.Rows);
            Assert.Equal(450_000m, Convert.ToDecimal(marginRow["revenue"]));
            Assert.Equal(300_000m, Convert.ToDecimal(marginRow["total_cost"]));
            Assert.Equal(150_000m, Convert.ToDecimal(marginRow["gross_profit"]));
            Assert.Equal(33.33m, Convert.ToDecimal(marginRow["margin_pct"]));

            var salesByRep = await executor.ExecuteAsync(
                "Doanh số theo nhân viên",
                "SELECT sales_rep_id, order_count, total_revenue FROM vw_sales_by_rep");
            Assert.Equal(AiQueryLogStatuses.Succeeded, salesByRep.Status);
            Assert.Equal(2, salesByRep.RowCount);

            // Retryable column/syntax error
            var syntaxErr = await executor.ExecuteAsync(
                "Truy vấn cột sai",
                "SELECT nonexistent_col FROM vw_revenue_daily");
            Assert.Equal(AiQueryLogStatuses.ExecutionFailed, syntaxErr.Status);
            Assert.True(syntaxErr.IsRetryableSyntaxError);
            Assert.Equal(SqlFailureKind.SyntaxOrColumnError, syntaxErr.FailureKind);
            Assert.NotNull(syntaxErr.ErrorMessage);
        }

        // 1b. Accountant Tenant A: AR aging & contracts succeed; vw_sales_by_rep is blocked
        using (var scope = app.Services.CreateScope())
        {
            var tenantCtx = (MutableTenantContext)scope.ServiceProvider.GetRequiredService<ITenantContext>();
            tenantCtx.SetContext(tenantA.TenantId, tenantA.AccountantUserId, WorkspaceRoles.Accountant);
            var executor = scope.ServiceProvider.GetRequiredService<ISafeTextToSqlExecutor>();

            var arAging = await executor.ExecuteAsync(
                "Công nợ quá hạn",
                "SELECT invoice_no, outstanding_amount, days_overdue, aging_bucket FROM vw_ar_aging");
            Assert.Equal(AiQueryLogStatuses.Succeeded, arAging.Status);
            var arRow = Assert.Single(arAging.Rows);
            Assert.Equal("INV-A-01", arRow["invoice_no"]?.ToString());
            Assert.Equal(150_000m, Convert.ToDecimal(arRow["outstanding_amount"]));
            Assert.True(Convert.ToInt64(arRow["days_overdue"]) >= 4);

            var contracts = await executor.ExecuteAsync(
                "Hợp đồng sắp hết hạn",
                "SELECT contract_no, days_until_expiry, contract_value FROM vw_contracts_status");
            Assert.Equal(AiQueryLogStatuses.Succeeded, contracts.Status);
            var contractRow = Assert.Single(contracts.Rows);
            Assert.Equal("HD-A-01", contractRow["contract_no"]?.ToString());
            Assert.True(Convert.ToInt64(contractRow["days_until_expiry"]) >= 14);

            var blockedSalesByRep = await executor.ExecuteAsync(
                "Xem doanh số từng sale",
                "SELECT * FROM vw_sales_by_rep");
            Assert.Equal(AiQueryLogStatuses.GuardrailBlocked, blockedSalesByRep.Status);
        }

        // 2. Owner Tenant B: isolated from Tenant A
        using (var scope = app.Services.CreateScope())
        {
            var tenantCtx = (MutableTenantContext)scope.ServiceProvider.GetRequiredService<ITenantContext>();
            tenantCtx.SetContext(tenantB.TenantId, tenantB.OwnerUserId, WorkspaceRoles.Owner);
            var executor = scope.ServiceProvider.GetRequiredService<ISafeTextToSqlExecutor>();

            var revB = await executor.ExecuteAsync(
                "Doanh thu Tenant B",
                "SELECT order_date, order_count, total_revenue FROM vw_revenue_daily");
            Assert.Equal(AiQueryLogStatuses.Succeeded, revB.Status);
            Assert.Single(revB.Rows);
            Assert.Equal(1L, Convert.ToInt64(revB.Rows[0]["order_count"]));
            Assert.Equal(900_000m, Convert.ToDecimal(revB.Rows[0]["total_revenue"]));
        }

        // 3. Sales1 Tenant A: sees ONLY own orders (SO-A-S1), NOT Sales2 (SO-A-S2) or Tenant B; blocked from vw_profit_margin
        using (var scope = app.Services.CreateScope())
        {
            var tenantCtx = (MutableTenantContext)scope.ServiceProvider.GetRequiredService<ITenantContext>();
            tenantCtx.SetContext(tenantA.TenantId, tenantA.Sales1UserId, WorkspaceRoles.SalesStaff);
            var executor = scope.ServiceProvider.GetRequiredService<ISafeTextToSqlExecutor>();

            var myOrders = await executor.ExecuteAsync(
                "Đơn hàng của tôi",
                "SELECT * FROM vw_my_sales_orders");
            Assert.Equal(AiQueryLogStatuses.Succeeded, myOrders.Status);
            var row = Assert.Single(myOrders.Rows);
            Assert.Equal("SO-A-S1", row["order_no"]?.ToString());
            Assert.DoesNotContain("unit_cost", myOrders.Columns, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("total_cost", myOrders.Columns, StringComparer.OrdinalIgnoreCase);

            var catalog = await executor.ExecuteAsync(
                "Giá bán và tồn kho",
                "SELECT * FROM vw_product_catalog_stock");
            Assert.Equal(AiQueryLogStatuses.Succeeded, catalog.Status);
            Assert.Contains("sale_price", catalog.Columns, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("qty_available", catalog.Columns, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("cost_price", catalog.Columns, StringComparer.OrdinalIgnoreCase);

            var blocked = await executor.ExecuteAsync(
                "Xem biên lợi nhuận",
                "SELECT * FROM vw_profit_margin");
            Assert.Equal(AiQueryLogStatuses.GuardrailBlocked, blocked.Status);
            Assert.Equal(SqlFailureKind.GuardrailRejected, blocked.FailureKind);
            Assert.False(blocked.IsRetryableSyntaxError);
            Assert.Null(blocked.ExecutedSql);
        }

        // 4. WarehouseManager Tenant A: inventory health & velocity contain zero cost/revenue/profit columns; blocked from vw_revenue_daily
        using (var scope = app.Services.CreateScope())
        {
            var tenantCtx = (MutableTenantContext)scope.ServiceProvider.GetRequiredService<ITenantContext>();
            tenantCtx.SetContext(tenantA.TenantId, tenantA.WarehouseUserId, WorkspaceRoles.WarehouseManager);
            var executor = scope.ServiceProvider.GetRequiredService<ISafeTextToSqlExecutor>();

            var invHealth = await executor.ExecuteAsync(
                "Tình trạng tồn kho",
                "SELECT * FROM vw_inventory_health");
            Assert.Equal(AiQueryLogStatuses.Succeeded, invHealth.Status);
            Assert.Single(invHealth.Rows);
            AssertForbiddenWarehouseColumnsAbsent(invHealth.Columns);

            var velocity = await executor.ExecuteAsync(
                "Tốc độ bán sản phẩm",
                "SELECT * FROM vw_product_velocity");
            Assert.Equal(AiQueryLogStatuses.Succeeded, velocity.Status);
            Assert.Single(velocity.Rows);
            AssertForbiddenWarehouseColumnsAbsent(velocity.Columns);

            var blockedRev = await executor.ExecuteAsync(
                "Xem doanh thu",
                "SELECT * FROM vw_revenue_daily");
            Assert.Equal(AiQueryLogStatuses.GuardrailBlocked, blockedRev.Status);
        }

        // 5. Verify ai_query_logs recorded both succeeded, blocked, and failed queries AND respects tenant Global Query Filter
        using (var scope = app.Services.CreateScope())
        {
            var tenantCtx = (MutableTenantContext)scope.ServiceProvider.GetRequiredService<ITenantContext>();
            tenantCtx.SetContext(tenantA.TenantId, tenantA.OwnerUserId, WorkspaceRoles.Owner);
            var aiDb = scope.ServiceProvider.GetRequiredService<AiAgentDbContext>();

            var logsA = await aiDb.AiQueryLogs.AsNoTracking().ToListAsync();
            Assert.Equal(14, logsA.Count);
            Assert.All(logsA, l => Assert.Equal(tenantA.TenantId, l.TenantId));
            Assert.Contains(logsA, l => l.Status == AiQueryLogStatuses.Succeeded && l.RowCount == 200);
            Assert.Contains(logsA, l => l.Status == AiQueryLogStatuses.GuardrailBlocked && l.WorkspaceRole == WorkspaceRoles.SalesStaff && l.DbRole == "ai_ro_sales");
            Assert.Contains(logsA, l => l.Status == AiQueryLogStatuses.GuardrailBlocked && l.WorkspaceRole == WorkspaceRoles.WarehouseManager && l.DbRole == "ai_ro_warehouse");
            Assert.Contains(logsA, l => l.Status == AiQueryLogStatuses.GuardrailBlocked && l.WorkspaceRole == WorkspaceRoles.Accountant && l.DbRole == "ai_ro_accountant");
            Assert.Contains(logsA, l => l.Status == AiQueryLogStatuses.ExecutionFailed && l.ExecutedSql != null);

            tenantCtx.SetContext(tenantB.TenantId, tenantB.OwnerUserId, WorkspaceRoles.Owner);
            var logsB = await aiDb.AiQueryLogs.AsNoTracking().ToListAsync();
            Assert.Single(logsB);
            Assert.All(logsB, l => Assert.Equal(tenantB.TenantId, l.TenantId));

            // Fail-closed when tenant context is cleared
            tenantCtx.Clear();
            Assert.Empty(await aiDb.AiQueryLogs.AsNoTracking().ToListAsync());
        }
    }

    [Fact]
    public async Task SafeExecutor_ClassifiesTimeoutAsNonRetryable_AndLogsToAiQueryLogs()
    {
        await using var app = new SqlSecurityTestFactory(timeoutMs: 50);
        await app.InitializeAsync();
        var tenantA = await app.BootstrapTenantWithAllRolesAsync("SQL Timeout Alpha", "sql-timeout-alpha");
        await SeedErpDatasetAsync(app, tenantA, tenantA);

        using var scope = app.Services.CreateScope();
        var tenantCtx = (MutableTenantContext)scope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenantCtx.SetContext(tenantA.TenantId, tenantA.OwnerUserId, WorkspaceRoles.Owner);
        var executor = scope.ServiceProvider.GetRequiredService<ISafeTextToSqlExecutor>();

        var timeoutResult = await executor.ExecuteAsync(
            "Truy vấn nặng gây timeout",
            "WITH RECURSIVE cnt(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM cnt WHERE n < 50000000) SELECT MAX(cnt.n) FROM cnt CROSS JOIN vw_revenue_daily");

        Assert.Equal(AiQueryLogStatuses.ExecutionFailed, timeoutResult.Status);
        Assert.Equal(SqlFailureKind.Timeout, timeoutResult.FailureKind);
        Assert.False(timeoutResult.IsRetryableSyntaxError);
        Assert.NotNull(timeoutResult.ErrorMessage);

        var aiDb = scope.ServiceProvider.GetRequiredService<AiAgentDbContext>();
        var log = await aiDb.AiQueryLogs.AsNoTracking().SingleAsync();
        Assert.Equal(AiQueryLogStatuses.ExecutionFailed, log.Status);
        Assert.Equal("ai_ro_owner", log.DbRole);
    }

    [Fact]
    [Trait("Category", "PostgresDocker")]
    public async Task PostgresEngine_AiRoRoles_EnforceForceRlsAndZeroBaseTableAccess()
    {
        var root = GetRepoRoot();
        var rolesSql = await File.ReadAllTextAsync(Path.Combine(root, "database", "scripts", "01_extensions_and_roles.sql"));
        var rlsSql = await File.ReadAllTextAsync(Path.Combine(root, "database", "scripts", "02_rls_policies.sql"));
        var viewsSql = await File.ReadAllTextAsync(Path.Combine(root, "database", "scripts", "03_analytical_views.sql"));

        await using var postgres = new PostgreSqlBuilder()
            .WithImage("pgvector/pgvector:pg16")
            .Build();
        await postgres.StartAsync();

        var connString = postgres.GetConnectionString();
        await using (var setupConn = new NpgsqlConnection(connString))
        {
            await setupConn.OpenAsync();
            await using var cmd1 = new NpgsqlCommand(rolesSql, setupConn);
            await cmd1.ExecuteNonQueryAsync();
            await using var passCmd = new NpgsqlCommand(
                "ALTER ROLE app_rw_role WITH PASSWORD 'app_rw_test_pass'; ALTER ROLE ai_connector WITH PASSWORD 'ai_conn_test_pass';",
                setupConn);
            await passCmd.ExecuteNonQueryAsync();
        }

        var tenantContext = new MutableTenantContext();
        var interceptor = new TenantSessionInterceptor(tenantContext);

        await using (var idDb = new IdentityDbContext(
            new DbContextOptionsBuilder<IdentityDbContext>().UseNpgsql(connString).AddInterceptors(interceptor).Options,
            tenantContext))
        {
            await idDb.Database.EnsureCreatedAsync();
        }

        await using (var erpDb = new ErpDbContext(
            new DbContextOptionsBuilder<ErpDbContext>().UseNpgsql(connString).AddInterceptors(interceptor).Options,
            tenantContext))
        {
            await erpDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
        }

        await using (var aiDb = new AiAgentDbContext(
            new DbContextOptionsBuilder<AiAgentDbContext>().UseNpgsql(connString).AddInterceptors(interceptor).Options,
            tenantContext))
        {
            await aiDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
        }

        await using (var anomalyDb = new AnomalyAutomationDbContext(
            new DbContextOptionsBuilder<AnomalyAutomationDbContext>().UseNpgsql(connString).AddInterceptors(interceptor).Options,
            tenantContext))
        {
            await anomalyDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
        }

        await using (var scriptConn = new NpgsqlConnection(connString))
        {
            await scriptConn.OpenAsync();
            await using (var cmdRls = new NpgsqlCommand(rlsSql, scriptConn))
            {
                await cmdRls.ExecuteNonQueryAsync();
            }

            // Execute 03_analytical_views.sql twice to verify idempotency
            await using (var cmdViews1 = new NpgsqlCommand(viewsSql, scriptConn))
            {
                await cmdViews1.ExecuteNonQueryAsync();
            }

            await using (var cmdViews2 = new NpgsqlCommand(viewsSql, scriptConn))
            {
                await cmdViews2.ExecuteNonQueryAsync();
            }
        }

        var appRwConnString = new NpgsqlConnectionStringBuilder(connString)
        {
            Username = "app_rw_role",
            Password = "app_rw_test_pass"
        }.ConnectionString;

        var aiConnectorConnString = new NpgsqlConnectionStringBuilder(connString)
        {
            Username = "ai_connector",
            Password = "ai_conn_test_pass"
        }.ConnectionString;

        var tenantAId = Guid.NewGuid();
        var tenantBId = Guid.NewGuid();
        var ownerAId = Guid.NewGuid();
        var ownerBId = Guid.NewGuid();
        var sales1AId = Guid.NewGuid();
        var sales2AId = Guid.NewGuid();

        await using (var erpRw = new ErpDbContext(
            new DbContextOptionsBuilder<ErpDbContext>().UseNpgsql(appRwConnString).AddInterceptors(interceptor).Options,
            tenantContext))
        {
            await SeedDirectErpRowsAsync(erpRw, tenantAId, sales1AId, sales2AId, "A", 150_000m, 300_000m, 5);
            await SeedDirectErpRowsAsync(erpRw, tenantBId, ownerBId, null, "B", 900_000m, 0m, 3);
        }

        // 1. Direct PostgreSQL engine enforcement checks bypassing C# guardrail:
        await using (var aiConn = new NpgsqlConnection(aiConnectorConnString))
        {
            await aiConn.OpenAsync();

            // ai_connector alone (NOINHERIT) has ZERO access even to vw_revenue_daily
            await using (var tx = await aiConn.BeginTransactionAsync())
            {
                var ex = await Assert.ThrowsAsync<PostgresException>(async () =>
                {
                    await using var cmd = new NpgsqlCommand("SELECT * FROM vw_revenue_daily", aiConn, tx);
                    await cmd.ExecuteReaderAsync();
                });
                Assert.Equal("42501", ex.SqlState);
                await tx.RollbackAsync();
            }

            // ai_ro_sales is DENIED directly on users, sales_orders, and vw_profit_margin (42501 insufficient_privilege)
            await using (var tx = await aiConn.BeginTransactionAsync())
            {
                await using (var roleCmd = new NpgsqlCommand("SET TRANSACTION READ ONLY; SET LOCAL ROLE ai_ro_sales;", aiConn, tx))
                {
                    await roleCmd.ExecuteNonQueryAsync();
                }

                var exUsers = await Assert.ThrowsAsync<PostgresException>(async () =>
                {
                    await using var cmd = new NpgsqlCommand("SELECT * FROM users", aiConn, tx);
                    await cmd.ExecuteReaderAsync();
                });
                Assert.Equal("42501", exUsers.SqlState);
                await tx.RollbackAsync();
            }

            await using (var tx = await aiConn.BeginTransactionAsync())
            {
                await using (var roleCmd = new NpgsqlCommand("SET TRANSACTION READ ONLY; SET LOCAL ROLE ai_ro_sales;", aiConn, tx))
                {
                    await roleCmd.ExecuteNonQueryAsync();
                }

                var exProfit = await Assert.ThrowsAsync<PostgresException>(async () =>
                {
                    await using var cmd = new NpgsqlCommand("SELECT * FROM vw_profit_margin", aiConn, tx);
                    await cmd.ExecuteReaderAsync();
                });
                Assert.Equal("42501", exProfit.SqlState);
                await tx.RollbackAsync();
            }
        }

        // 2. SafeTextToSqlExecutor against live PostgreSQL 16 via ai_connector
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:AiReadOnly"] = aiConnectorConnString
            })
            .Build();

        await using var aiDbRw = new AiAgentDbContext(
            new DbContextOptionsBuilder<AiAgentDbContext>().UseNpgsql(appRwConnString).AddInterceptors(interceptor).Options,
            tenantContext);

        var executor = new SafeTextToSqlExecutor(
            aiDbRw,
            tenantContext,
            new SemanticViewRegistry(),
            new StaticSqlGuardrail(),
            config);

        // Owner A sees ONLY Tenant A revenue via FORCE RLS
        tenantContext.SetContext(tenantAId, ownerAId, WorkspaceRoles.Owner);
        var pgRevA = await executor.ExecuteAsync("Doanh thu", "SELECT order_count, total_revenue FROM vw_revenue_daily");
        Assert.Equal(AiQueryLogStatuses.Succeeded, pgRevA.Status);
        var revRow = Assert.Single(pgRevA.Rows);
        Assert.Equal(2L, Convert.ToInt64(revRow["order_count"]));
        Assert.Equal(450_000m, Convert.ToDecimal(revRow["total_revenue"]));

        // Sales1 A sees ONLY Sales1's own orders in vw_my_sales_orders
        tenantContext.SetContext(tenantAId, sales1AId, WorkspaceRoles.SalesStaff);
        var pgSales1 = await executor.ExecuteAsync("Đơn hàng của tôi", "SELECT order_no, total_amount FROM vw_my_sales_orders");
        Assert.Equal(AiQueryLogStatuses.Succeeded, pgSales1.Status);
        var salesRow = Assert.Single(pgSales1.Rows);
        Assert.Equal("SO-A-S1", salesRow["order_no"]?.ToString());

        // Syntax/column error classified as retryable on live PostgreSQL (42703)
        tenantContext.SetContext(tenantAId, ownerAId, WorkspaceRoles.Owner);
        var pgBadCol = await executor.ExecuteAsync("Sai tên cột", "SELECT missing_col FROM vw_revenue_daily");
        Assert.Equal(AiQueryLogStatuses.ExecutionFailed, pgBadCol.Status);
        Assert.True(pgBadCol.IsRetryableSyntaxError);
        Assert.Equal(SqlFailureKind.SyntaxOrColumnError, pgBadCol.FailureKind);
    }

    private static void AssertForbiddenWarehouseColumnsAbsent(IReadOnlyList<string> columns)
    {
        foreach (var forbidden in new[] { "cost_price", "unit_cost", "total_cost", "revenue", "profit", "gross_profit" })
        {
            Assert.DoesNotContain(forbidden, columns, StringComparer.OrdinalIgnoreCase);
        }
    }

    private static async Task SeedErpDatasetAsync(
        SqlSecurityTestFactory app,
        TenantRoleBundle tenantA,
        TenantRoleBundle tenantB)
    {
        using var scope = app.Services.CreateScope();
        var tenantCtx = (MutableTenantContext)scope.ServiceProvider.GetRequiredService<ITenantContext>();
        var erpDb = scope.ServiceProvider.GetRequiredService<ErpDbContext>();

        tenantCtx.SetContext(tenantA.TenantId, tenantA.OwnerUserId, WorkspaceRoles.Owner);
        await SeedDirectErpRowsAsync(erpDb, tenantA.TenantId, tenantA.Sales1UserId, tenantA.Sales2UserId, "A", 150_000m, 300_000m, 210);

        tenantCtx.SetContext(tenantB.TenantId, tenantB.OwnerUserId, WorkspaceRoles.Owner);
        await SeedDirectErpRowsAsync(erpDb, tenantB.TenantId, tenantB.Sales1UserId, null, "B", 900_000m, 0m, 5);

        tenantCtx.Clear();
    }

    private static async Task SeedDirectErpRowsAsync(
        ErpDbContext erpDb,
        Guid tenantId,
        Guid sales1UserId,
        Guid? sales2UserId,
        string prefix,
        decimal order1Amount,
        decimal order2Amount,
        int txnCount)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await erpDb.ExecuteInTenantTransactionAsync(tenantId, async ct =>
        {
            var wh = new Warehouse
            {
                TenantId = tenantId,
                Code = $"WH-{prefix}",
                Name = $"Kho {prefix}",
                IsDefault = true
            };
            var prod = new Product
            {
                TenantId = tenantId,
                Sku = $"{prefix}-SKU-01",
                Name = $"Sản phẩm {prefix}",
                Category = "Điện máy",
                Unit = "Cái",
                CostPrice = 100_000m,
                SalePrice = 150_000m,
                ReorderPoint = 5m,
                LeadTimeDays = 3,
                IsActive = true
            };
            var balance = new InventoryBalance
            {
                TenantId = tenantId,
                WarehouseId = wh.Id,
                ProductId = prod.Id,
                QtyOnHand = 50m,
                QtyReserved = 5m
            };
            var cust = new Customer
            {
                TenantId = tenantId,
                Code = $"KH-{prefix}",
                Name = $"Khách hàng {prefix}",
                Segment = "B2B"
            };
            var order1 = new SalesOrder
            {
                TenantId = tenantId,
                OrderNo = $"SO-{prefix}-S1",
                CustomerId = cust.Id,
                SalesRepId = sales1UserId,
                WarehouseId = wh.Id,
                OrderDate = today,
                Origin = OrderOrigins.BuiltInErp,
                Status = SalesOrderStatuses.Confirmed,
                Subtotal = order1Amount,
                TotalAmount = order1Amount,
                TotalCost = 100_000m
            };
            var item1 = new SalesOrderItem
            {
                TenantId = tenantId,
                SalesOrderId = order1.Id,
                ProductId = prod.Id,
                Qty = 1m,
                UnitPrice = order1Amount,
                UnitCost = 100_000m,
                LineTotal = order1Amount
            };

            erpDb.Warehouses.Add(wh);
            erpDb.Products.Add(prod);
            erpDb.InventoryBalances.Add(balance);
            erpDb.Customers.Add(cust);
            erpDb.SalesOrders.Add(order1);
            erpDb.SalesOrderItems.Add(item1);

            if (sales2UserId.HasValue && order2Amount > 0m)
            {
                var order2 = new SalesOrder
                {
                    TenantId = tenantId,
                    OrderNo = $"SO-{prefix}-S2",
                    CustomerId = cust.Id,
                    SalesRepId = sales2UserId.Value,
                    WarehouseId = wh.Id,
                    OrderDate = today,
                    Origin = OrderOrigins.BuiltInErp,
                    Status = SalesOrderStatuses.Completed,
                    Subtotal = order2Amount,
                    TotalAmount = order2Amount,
                    TotalCost = 200_000m
                };
                var item2 = new SalesOrderItem
                {
                    TenantId = tenantId,
                    SalesOrderId = order2.Id,
                    ProductId = prod.Id,
                    Qty = 2m,
                    UnitPrice = order2Amount / 2m,
                    UnitCost = 100_000m,
                    LineTotal = order2Amount
                };
                erpDb.SalesOrders.Add(order2);
                erpDb.SalesOrderItems.Add(item2);
            }

            erpDb.Invoices.Add(new Invoice
            {
                TenantId = tenantId,
                InvoiceNo = $"INV-{prefix}-01",
                SalesOrderId = order1.Id,
                CustomerId = cust.Id,
                IssueDate = today.AddDays(-20),
                DueDate = today.AddDays(-5),
                TotalAmount = order1Amount,
                PaidAmount = 0m,
                Status = InvoiceStatuses.Overdue,
                Origin = OrderOrigins.BuiltInErp
            });

            erpDb.Contracts.Add(new Contract
            {
                TenantId = tenantId,
                ContractNo = $"HD-{prefix}-01",
                Title = $"Hợp đồng {prefix}",
                CounterpartyType = CounterpartyTypes.Customer,
                CounterpartyName = cust.Name,
                StartDate = today.AddMonths(-6),
                EndDate = today.AddDays(15),
                ContractValue = 500_000_000m,
                Status = ContractStatuses.Active
            });

            var baseTime = DateTimeOffset.UtcNow;
            for (var i = 0; i < txnCount; i++)
            {
                erpDb.InventoryTransactions.Add(new InventoryTransaction
                {
                    TenantId = tenantId,
                    WarehouseId = wh.Id,
                    ProductId = prod.Id,
                    TxnType = InventoryTxnTypes.In,
                    QtyDelta = 1m,
                    UnitCost = 100_000m,
                    RefType = InventoryRefTypes.ManualAdjust,
                    OccurredAt = baseTime.AddMinutes(-i)
                });
            }

            await erpDb.SaveChangesAsync(ct);
            return true;
        });
    }

    private sealed record TenantRoleBundle(
        Guid TenantId,
        Guid OwnerUserId,
        Guid AccountantUserId,
        Guid WarehouseUserId,
        Guid Sales1UserId,
        Guid Sales2UserId);

    private sealed class SqlSecurityTestFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"sme_sql_test_{Guid.NewGuid():N}.db");
        private readonly string _connectionString;
        private readonly int? _timeoutMs;
        private string? _adminToken;

        public SqlSecurityTestFactory(int? timeoutMs = null)
        {
            _connectionString = $"Data Source={_dbPath};Default Timeout=5";
            _timeoutMs = timeoutMs;
        }

        public async Task InitializeAsync()
        {
            await using var setupConn = new SqliteConnection(_connectionString);
            await setupConn.OpenAsync();
            await using (var walCmd = setupConn.CreateCommand())
            {
                walCmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
                await walCmd.ExecuteNonQueryAsync();
            }

            using var scope = Services.CreateScope();
            var identityDb = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            await identityDb.Database.EnsureCreatedAsync();

            var erpDb = scope.ServiceProvider.GetRequiredService<ErpDbContext>();
            await erpDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();

            var aiDb = scope.ServiceProvider.GetRequiredService<AiAgentDbContext>();
            await aiDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();

            var anomalyDb = scope.ServiceProvider.GetRequiredService<AnomalyAutomationDbContext>();
            await anomalyDb.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
        }

        public HttpClient CreateAuthorizedClient(string accessToken)
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            return client;
        }

        public async Task<TenantRoleBundle> BootstrapTenantWithAllRolesAsync(string name, string slug)
        {
            _adminToken ??= await EnsureAdminTokenAsync();

            using var adminClient = CreateAuthorizedClient(_adminToken);
            var provisionResp = await adminClient.PostAsJsonAsync("/api/v1/admin/tenants", new
            {
                name,
                slug,
                plan = "Pro",
                timezone = "Asia/Ho_Chi_Minh",
                currencyCode = "VND",
                replyToEmail = $"reply@{slug}.vn",
                monthlyTokenQuota = 1_000_000L,
                ownerEmail = $"owner@{slug}.vn",
                warehousePrMaxQtyLimit = 50
            });
            provisionResp.EnsureSuccessStatusCode();
            var provisioned = (await provisionResp.Content.ReadFromJsonAsync<ProvisionTenantResponse>(JsonWebOptions))!;

            using var anonClient = CreateClient();
            var ownerAuth = await AcceptInvitationAsync(anonClient, provisioned.OwnerInvitation.InviteToken, "Owner User");
            using var ownerClient = CreateAuthorizedClient(ownerAuth.AccessToken);

            var accAuth = await InviteAndAcceptAsync(ownerClient, anonClient, $"acc@{slug}.vn", WorkspaceRoles.Accountant, "Accountant User");
            var whAuth = await InviteAndAcceptAsync(ownerClient, anonClient, $"wh@{slug}.vn", WorkspaceRoles.WarehouseManager, "Warehouse User");
            var sales1Auth = await InviteAndAcceptAsync(ownerClient, anonClient, $"sales1@{slug}.vn", WorkspaceRoles.SalesStaff, "Sales One");
            var sales2Auth = await InviteAndAcceptAsync(ownerClient, anonClient, $"sales2@{slug}.vn", WorkspaceRoles.SalesStaff, "Sales Two");

            return new TenantRoleBundle(
                provisioned.Tenant.Id,
                ownerAuth.User.Id,
                accAuth.User.Id,
                whAuth.User.Id,
                sales1Auth.User.Id,
                sales2Auth.User.Id);
        }

        private async Task<string> EnsureAdminTokenAsync()
        {
            const string adminEmail = "sql-platform-admin@sme.local";
            const string adminPass = "AdminPass123!";

            using (var scope = Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
                if (!await db.Users.AnyAsync(u => u.Email == adminEmail))
                {
                    db.Users.Add(new User
                    {
                        Email = adminEmail,
                        PasswordHash = BCrypt.Net.BCrypt.HashPassword(adminPass),
                        FullName = "Platform Root",
                        SystemRole = SystemRoles.PlatformAdmin,
                        IsActive = true
                    });
                    await db.SaveChangesAsync();
                }
            }

            using var client = CreateClient();
            var loginResp = await client.PostAsJsonAsync("/api/v1/auth/login", new
            {
                email = adminEmail,
                password = adminPass
            });
            loginResp.EnsureSuccessStatusCode();
            return (await loginResp.Content.ReadFromJsonAsync<AuthResponse>(JsonWebOptions))!.AccessToken;
        }

        private static async Task<AuthResponse> InviteAndAcceptAsync(
            HttpClient ownerClient,
            HttpClient anonClient,
            string email,
            string role,
            string fullName)
        {
            var inviteResp = await ownerClient.PostAsJsonAsync("/api/v1/workspace/invitations", new { email, role });
            inviteResp.EnsureSuccessStatusCode();
            var invite = (await inviteResp.Content.ReadFromJsonAsync<InviteMemberResponse>(JsonWebOptions))!;
            return await AcceptInvitationAsync(anonClient, invite.InviteToken, fullName);
        }

        private static async Task<AuthResponse> AcceptInvitationAsync(HttpClient anonClient, string token, string fullName)
        {
            var resp = await anonClient.PostAsJsonAsync("/api/v1/auth/accept-invitation", new
            {
                token,
                password = "MemberPass123!",
                fullName
            });
            resp.EnsureSuccessStatusCode();
            return (await resp.Content.ReadFromJsonAsync<AuthResponse>(JsonWebOptions))!;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["Database:Provider"] = "Sqlite",
                    ["ConnectionStrings:DefaultConnection"] = _connectionString,
                    ["Hangfire:EnableServer"] = "false",
                    ["Jwt:Issuer"] = "SmeAssistant",
                    ["Jwt:Audience"] = "SmeAssistant.Client",
                    ["Jwt:SigningKey"] = "TEST_ONLY_SIGNING_KEY_AT_LEAST_32_CHARS_LONG!",
                    ["Jwt:AccessTokenMinutes"] = "15",
                    ["Jwt:RefreshTokenDays"] = "7"
                };

                if (_timeoutMs.HasValue)
                {
                    settings["AiAgent:SqlTimeoutMs"] = _timeoutMs.Value.ToString();
                }

                config.AddInMemoryCollection(settings);
            });
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBackgroundJobClient>();
                services.AddSingleton<IBackgroundJobClient>(new NoOpBackgroundJobClient());
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
            {
                var path = _dbPath + suffix;
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }
    }

    private sealed class NoOpBackgroundJobClient : IBackgroundJobClient
    {
        public string Create(Job job, IState state) => Guid.NewGuid().ToString("N");
        public bool ChangeState(string jobId, IState state, string expectedState) => true;
    }
}

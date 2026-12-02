using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using SmeAssistant.Modules.AiAgent.Domain;
using SmeAssistant.Modules.AiAgent.Persistence;
using SmeAssistant.SharedKernel.Diagnostics;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.AiAgent.Sql;

public enum SqlFailureKind
{
    None = 0,
    GuardrailRejected = 1,
    SyntaxOrColumnError = 2,
    Timeout = 3,
    PermissionOrSecurityError = 4,
    ExecutionError = 5
}

public sealed class SafeSqlExecutionOptions
{
    public const string SectionName = "AiAgent";
    public const int MaxRowLimit = 200;
    public const int MaxTimeoutMs = 5000;

    /// <summary>
    /// Execution timeout in milliseconds (always clamped to [50, 5000]).
    /// </summary>
    public int SqlTimeoutMs { get; set; } = MaxTimeoutMs;
}

public sealed record SqlExecutionResult(
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows,
    int RowCount,
    bool WasTruncated,
    string? ExecutedSql,
    long LatencyMs,
    string Status,
    string? ErrorMessage,
    bool IsRetryableSyntaxError,
    SqlFailureKind FailureKind = SqlFailureKind.None);

public interface ISafeTextToSqlExecutor
{
    Task<SqlExecutionResult> ExecuteAsync(
        string naturalQuestion,
        string generatedSql,
        CancellationToken ct = default);
}

/// <summary>
/// Executes validated read-only SQL queries inside strict PostgreSQL read-only role-switched
/// transactions (or parity TEMP views on SQLite), enforces LIMIT 200 and 5000ms timeout,
/// classifies errors, and logs every attempt to ai_query_logs.
/// </summary>
public sealed class SafeTextToSqlExecutor : ISafeTextToSqlExecutor
{
    private readonly AiAgentDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly ISemanticViewRegistry _viewRegistry;
    private readonly IStaticSqlGuardrail _guardrail;
    private readonly IConfiguration _configuration;
    private readonly TimeProvider _timeProvider;
    private readonly int _timeoutMs;

    public SafeTextToSqlExecutor(
        AiAgentDbContext db,
        ITenantContext tenantContext,
        ISemanticViewRegistry viewRegistry,
        IStaticSqlGuardrail guardrail,
        IConfiguration configuration,
        IOptions<SafeSqlExecutionOptions>? options = null,
        TimeProvider? timeProvider = null)
    {
        _db = db;
        _tenantContext = tenantContext;
        _viewRegistry = viewRegistry;
        _guardrail = guardrail;
        _configuration = configuration;
        _timeProvider = timeProvider ?? TimeProvider.System;

        var configuredTimeout = options?.Value.SqlTimeoutMs
            ?? configuration.GetValue<int?>($"{SafeSqlExecutionOptions.SectionName}:SqlTimeoutMs")
            ?? SafeSqlExecutionOptions.MaxTimeoutMs;
        _timeoutMs = Math.Clamp(configuredTimeout, 50, SafeSqlExecutionOptions.MaxTimeoutMs);
    }

    public async Task<SqlExecutionResult> ExecuteAsync(
        string naturalQuestion,
        string generatedSql,
        CancellationToken ct = default)
    {
        var question = naturalQuestion ?? string.Empty;
        var rawSql = generatedSql ?? string.Empty;
        var startedAt = Stopwatch.GetTimestamp();

        if (!_tenantContext.TenantId.HasValue || string.IsNullOrWhiteSpace(_tenantContext.WorkspaceRole))
        {
            return new SqlExecutionResult(
                Array.Empty<string>(),
                Array.Empty<IReadOnlyDictionary<string, object?>>(),
                0,
                false,
                null,
                ElapsedMs(startedAt),
                AiQueryLogStatuses.GuardrailBlocked,
                "Missing active tenant or workspace role context.",
                false,
                SqlFailureKind.GuardrailRejected);
        }

        var tenantId = _tenantContext.TenantId.Value;
        var userId = _tenantContext.UserId;
        var workspaceRole = _tenantContext.WorkspaceRole!;

        using var activity = SmeAssistantDiagnostics.ActivitySource.StartActivity("AiAgent.TextToSql");
        activity?.SetTag("tenant.id", tenantId);
        activity?.SetTag("workspace.role", workspaceRole);

        if (!SemanticViewRegistry.TryGetDbReadOnlyRole(workspaceRole, out var dbRole))
        {
            var reason = $"Workspace role '{workspaceRole}' is not authorized for analytical SQL queries.";
            var latency = ElapsedMs(startedAt);
            await LogAttemptAsync(
                tenantId, userId, workspaceRole, "none", question, rawSql, null,
                AiQueryLogStatuses.GuardrailBlocked, reason, 0, latency, ct).ConfigureAwait(false);

            return BlockedResult(reason, latency);
        }

        var allowedViews = _viewRegistry.GetAllowedViews(workspaceRole);
        var validation = _guardrail.Validate(rawSql, allowedViews);
        if (!validation.IsAllowed)
        {
            var reason = validation.RejectionReason ?? "SQL rejected by static guardrail.";
            var latency = ElapsedMs(startedAt);
            await LogAttemptAsync(
                tenantId, userId, workspaceRole, dbRole, question, rawSql, null,
                AiQueryLogStatuses.GuardrailBlocked, reason, 0, latency, ct).ConfigureAwait(false);

            return BlockedResult(reason, latency);
        }

        var executedSql = $"SELECT * FROM ({validation.SanitizedSql}) AS _sme_q LIMIT {SafeSqlExecutionOptions.MaxRowLimit}";

        try
        {
            IReadOnlyList<string> columns;
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows;

            if (_db.Database.IsNpgsql())
            {
                (columns, rows) = await ExecutePostgresReadOnlyAsync(
                    tenantId, userId, dbRole, executedSql, ct).ConfigureAwait(false);
            }
            else if (_db.Database.IsRelational())
            {
                (columns, rows) = await ExecuteSqliteParityAsync(
                    tenantId, userId, allowedViews, executedSql, ct).ConfigureAwait(false);
            }
            else
            {
                throw new InvalidOperationException("A relational database provider is required to execute Text-to-SQL queries.");
            }

            var latency = ElapsedMs(startedAt);
            var truncated = rows.Count >= SafeSqlExecutionOptions.MaxRowLimit;

            await LogAttemptAsync(
                tenantId, userId, workspaceRole, dbRole, question, rawSql, executedSql,
                AiQueryLogStatuses.Succeeded, null, rows.Count, latency, ct).ConfigureAwait(false);

            return new SqlExecutionResult(
                columns,
                rows,
                rows.Count,
                truncated,
                executedSql,
                latency,
                AiQueryLogStatuses.Succeeded,
                null,
                false,
                SqlFailureKind.None);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            var latency = ElapsedMs(startedAt);
            await LogAttemptAsync(
                tenantId, userId, workspaceRole, dbRole, question, rawSql, executedSql,
                AiQueryLogStatuses.ExecutionFailed, ex.Message, 0, latency, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            var latency = ElapsedMs(startedAt);
            var (failureKind, retryable, message) = ClassifyFailure(ex, ct);

            await LogAttemptAsync(
                tenantId, userId, workspaceRole, dbRole, question, rawSql, executedSql,
                AiQueryLogStatuses.ExecutionFailed, message, 0, latency, ct).ConfigureAwait(false);

            return new SqlExecutionResult(
                Array.Empty<string>(),
                Array.Empty<IReadOnlyDictionary<string, object?>>(),
                0,
                false,
                executedSql,
                latency,
                AiQueryLogStatuses.ExecutionFailed,
                message,
                retryable,
                failureKind);
        }
    }

    private async Task<(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows)> ExecutePostgresReadOnlyAsync(
        Guid tenantId,
        Guid? userId,
        string dbRole,
        string executedSql,
        CancellationToken ct)
    {
        var aiRoConnectionString = _configuration.GetConnectionString("AiReadOnly")
            ?? _configuration.GetConnectionString("AiReadOnlyConnection");

        if (string.IsNullOrWhiteSpace(aiRoConnectionString))
        {
            throw new InvalidOperationException(
                "ConnectionStrings:AiReadOnly (or ConnectionStrings:AiReadOnlyConnection) must be configured for PostgreSQL Text-to-SQL.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_timeoutMs);
        var execToken = timeoutCts.Token;

        await using var connection = new NpgsqlConnection(aiRoConnectionString);
        await connection.OpenAsync(execToken).ConfigureAwait(false);

        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, execToken)
            .ConfigureAwait(false);

        try
        {
            // dbRole comes strictly from SemanticViewRegistry's closed constant allowlist.
            await using (var sessionCmd = connection.CreateCommand())
            {
                sessionCmd.Transaction = transaction;
                sessionCmd.CommandTimeout = CommandTimeoutSeconds();
                sessionCmd.CommandText = $"""
                    SET TRANSACTION READ ONLY;
                    SET LOCAL statement_timeout = '{_timeoutMs}ms';
                    SET LOCAL ROLE {dbRole};
                    SELECT set_config('app.current_tenant_id', @tenantId, true),
                           set_config('app.current_user_id', @userId, true);
                    """;

                var tenantParam = sessionCmd.CreateParameter();
                tenantParam.ParameterName = "@tenantId";
                tenantParam.DbType = DbType.String;
                tenantParam.Value = tenantId.ToString("D");
                sessionCmd.Parameters.Add(tenantParam);

                var userParam = sessionCmd.CreateParameter();
                userParam.ParameterName = "@userId";
                userParam.DbType = DbType.String;
                userParam.Value = userId?.ToString("D") ?? string.Empty;
                sessionCmd.Parameters.Add(userParam);

                await sessionCmd.ExecuteNonQueryAsync(execToken).ConfigureAwait(false);
            }

            await using var queryCmd = connection.CreateCommand();
            queryCmd.Transaction = transaction;
            queryCmd.CommandTimeout = CommandTimeoutSeconds();
            queryCmd.CommandText = executedSql;

            using var cancelReg = execToken.Register(() =>
            {
                try { queryCmd.Cancel(); } catch { }
            });

            await using var reader = await queryCmd.ExecuteReaderAsync(execToken).ConfigureAwait(false);
            var result = await ReadAllRowsAsync(reader, execToken).ConfigureAwait(false);
            await reader.CloseAsync().ConfigureAwait(false);
            await transaction.CommitAsync(execToken).ConfigureAwait(false);
            return result;
        }
        catch
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Connection/transaction may already be aborted after statement_timeout or permission error.
            }

            throw;
        }
    }

    private async Task<(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows)> ExecuteSqliteParityAsync(
        Guid tenantId,
        Guid? userId,
        IReadOnlySet<string> allowedViews,
        string executedSql,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_timeoutMs);
        var execToken = timeoutCts.Token;

        var connection = _db.Database.GetDbConnection();
        var shouldClose = false;
        if (connection.State != ConnectionState.Open)
        {
            await _db.Database.OpenConnectionAsync(execToken).ConfigureAwait(false);
            shouldClose = true;
        }

        try
        {
            await using (var setupCmd = connection.CreateCommand())
            {
                setupCmd.Transaction = _db.Database.CurrentTransaction?.GetDbTransaction();
                setupCmd.CommandTimeout = CommandTimeoutSeconds();
                setupCmd.CommandText = BuildSqliteTempViewsScript(tenantId, userId, allowedViews);
                await setupCmd.ExecuteNonQueryAsync(execToken).ConfigureAwait(false);
            }

            await using var queryCmd = connection.CreateCommand();
            queryCmd.Transaction = _db.Database.CurrentTransaction?.GetDbTransaction();
            queryCmd.CommandTimeout = CommandTimeoutSeconds();
            queryCmd.CommandText = executedSql;

            using var cancelReg = execToken.Register(() =>
            {
                try { queryCmd.Cancel(); } catch { }
            });

            await using var reader = await queryCmd.ExecuteReaderAsync(execToken).ConfigureAwait(false);
            return await ReadAllRowsAsync(reader, execToken).ConfigureAwait(false);
        }
        finally
        {
            if (shouldClose)
            {
                await _db.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
        }
    }

    private static string BuildSqliteTempViewsScript(
        Guid tenantId,
        Guid? userId,
        IReadOnlySet<string> allowedViews)
    {
        var tenantUpper = tenantId.ToString("D").ToUpperInvariant();
        var userPredicate = userId.HasValue
            ? $"so.sales_rep_id IS NOT NULL AND upper(so.sales_rep_id) = '{userId.Value.ToString("D").ToUpperInvariant()}'"
            : "1 = 0";

        var statements = new List<string>(AnalyticalViewNames.All.Count + allowedViews.Count);
        foreach (var viewName in AnalyticalViewNames.All)
        {
            statements.Add($"DROP VIEW IF EXISTS temp.{viewName};");
        }

        if (allowedViews.Contains(AnalyticalViewNames.VwRevenueDaily))
        {
            statements.Add($"""
                CREATE TEMP VIEW temp.vw_revenue_daily AS
                SELECT
                    so.order_date AS order_date,
                    CAST(COUNT(*) AS INTEGER) AS order_count,
                    ROUND(COALESCE(SUM(CAST(so.subtotal AS REAL)), 0.0), 2) AS gross_subtotal,
                    ROUND(COALESCE(SUM(CAST(so.discount_amount AS REAL)), 0.0), 2) AS discount_amount,
                    ROUND(COALESCE(SUM(CAST(so.tax_amount AS REAL)), 0.0), 2) AS tax_amount,
                    ROUND(COALESCE(SUM(CAST(so.total_amount AS REAL)), 0.0), 2) AS total_revenue,
                    ROUND(COALESCE(AVG(CAST(so.total_amount AS REAL)), 0.0), 2) AS avg_order_value
                FROM sales_orders so
                WHERE upper(so.tenant_id) = '{tenantUpper}'
                  AND so.status IN ('Confirmed', 'Completed')
                GROUP BY so.order_date;
                """);
        }

        if (allowedViews.Contains(AnalyticalViewNames.VwProfitMargin))
        {
            statements.Add($"""
                CREATE TEMP VIEW temp.vw_profit_margin AS
                SELECT
                    so.order_date AS order_date,
                    p.id AS product_id,
                    p.sku AS sku,
                    p.name AS product_name,
                    p.category AS category,
                    ROUND(COALESCE(SUM(CAST(soi.qty AS REAL)), 0.0), 4) AS qty_sold,
                    ROUND(COALESCE(SUM(CAST(soi.line_total AS REAL)), 0.0), 2) AS revenue,
                    ROUND(COALESCE(SUM(CAST(soi.qty AS REAL) * CAST(soi.unit_cost AS REAL)), 0.0), 2) AS total_cost,
                    ROUND(COALESCE(SUM(CAST(soi.line_total AS REAL) - (CAST(soi.qty AS REAL) * CAST(soi.unit_cost AS REAL))), 0.0), 2) AS gross_profit,
                    CASE
                        WHEN COALESCE(SUM(CAST(soi.line_total AS REAL)), 0.0) > 0.0
                        THEN ROUND((SUM(CAST(soi.line_total AS REAL) - (CAST(soi.qty AS REAL) * CAST(soi.unit_cost AS REAL))) / SUM(CAST(soi.line_total AS REAL))) * 100.0, 2)
                        ELSE 0.0
                    END AS margin_pct
                FROM sales_order_items soi
                INNER JOIN sales_orders so ON so.id = soi.sales_order_id
                INNER JOIN products p ON p.id = soi.product_id
                WHERE upper(soi.tenant_id) = '{tenantUpper}'
                  AND upper(so.tenant_id) = '{tenantUpper}'
                  AND upper(p.tenant_id) = '{tenantUpper}'
                  AND so.status IN ('Confirmed', 'Completed')
                GROUP BY so.order_date, p.id, p.sku, p.name, p.category;
                """);
        }

        if (allowedViews.Contains(AnalyticalViewNames.VwInventoryHealth))
        {
            statements.Add($"""
                CREATE TEMP VIEW temp.vw_inventory_health AS
                SELECT
                    w.id AS warehouse_id,
                    w.code AS warehouse_code,
                    w.name AS warehouse_name,
                    p.id AS product_id,
                    p.sku AS sku,
                    p.name AS product_name,
                    p.category AS category,
                    p.unit AS unit,
                    CAST(ib.qty_on_hand AS REAL) AS qty_on_hand,
                    CAST(ib.qty_reserved AS REAL) AS qty_reserved,
                    ROUND(CAST(ib.qty_on_hand AS REAL) - CAST(ib.qty_reserved AS REAL), 4) AS qty_available,
                    CAST(p.reorder_point AS REAL) AS reorder_point,
                    p.lead_time_days AS lead_time_days,
                    CASE WHEN (CAST(ib.qty_on_hand AS REAL) - CAST(ib.qty_reserved AS REAL)) <= CAST(p.reorder_point AS REAL) THEN 1 ELSE 0 END AS is_low_stock,
                    CASE
                        WHEN (CAST(ib.qty_on_hand AS REAL) - CAST(ib.qty_reserved AS REAL)) <= 0.0 THEN 'OutOfStock'
                        WHEN (CAST(ib.qty_on_hand AS REAL) - CAST(ib.qty_reserved AS REAL)) <= CAST(p.reorder_point AS REAL) THEN 'LowStock'
                        ELSE 'Healthy'
                    END AS stock_status,
                    p.is_active AS is_active
                FROM inventory_balances ib
                INNER JOIN warehouses w ON w.id = ib.warehouse_id
                INNER JOIN products p ON p.id = ib.product_id
                WHERE upper(ib.tenant_id) = '{tenantUpper}'
                  AND upper(w.tenant_id) = '{tenantUpper}'
                  AND upper(p.tenant_id) = '{tenantUpper}';
                """);
        }

        if (allowedViews.Contains(AnalyticalViewNames.VwStockMovements))
        {
            statements.Add($"""
                CREATE TEMP VIEW temp.vw_stock_movements AS
                SELECT
                    it.id AS transaction_id,
                    datetime((it.occurred_at - 621355968000000000) / 10000000, 'unixepoch') AS occurred_at,
                    w.id AS warehouse_id,
                    w.code AS warehouse_code,
                    w.name AS warehouse_name,
                    p.id AS product_id,
                    p.sku AS sku,
                    p.name AS product_name,
                    p.unit AS unit,
                    it.txn_type AS txn_type,
                    CAST(it.qty_delta AS REAL) AS qty_delta,
                    it.ref_type AS ref_type,
                    it.ref_id AS ref_id
                FROM inventory_transactions it
                INNER JOIN warehouses w ON w.id = it.warehouse_id
                INNER JOIN products p ON p.id = it.product_id
                WHERE upper(it.tenant_id) = '{tenantUpper}'
                  AND upper(w.tenant_id) = '{tenantUpper}'
                  AND upper(p.tenant_id) = '{tenantUpper}';
                """);
        }

        if (allowedViews.Contains(AnalyticalViewNames.VwProductVelocity))
        {
            statements.Add($"""
                CREATE TEMP VIEW temp.vw_product_velocity AS
                WITH inv_agg AS (
                    SELECT
                        ib.product_id,
                        ROUND(COALESCE(SUM(CAST(ib.qty_on_hand AS REAL) - CAST(ib.qty_reserved AS REAL)), 0.0), 4) AS qty_available
                    FROM inventory_balances ib
                    WHERE upper(ib.tenant_id) = '{tenantUpper}'
                    GROUP BY ib.product_id
                ),
                sales_agg AS (
                    SELECT
                        soi.product_id,
                        ROUND(COALESCE(SUM(CASE WHEN so.order_date >= date('now', '-14 days') THEN CAST(soi.qty AS REAL) ELSE 0.0 END), 0.0), 4) AS qty_sold_14d,
                        ROUND(COALESCE(SUM(CASE WHEN so.order_date >= date('now', '-30 days') THEN CAST(soi.qty AS REAL) ELSE 0.0 END), 0.0), 4) AS qty_sold_30d,
                        ROUND(COALESCE(SUM(CASE WHEN so.order_date >= date('now', '-60 days') THEN CAST(soi.qty AS REAL) ELSE 0.0 END), 0.0), 4) AS qty_sold_60d,
                        MAX(so.order_date) AS last_sold_date
                    FROM sales_order_items soi
                    INNER JOIN sales_orders so ON so.id = soi.sales_order_id
                    WHERE upper(soi.tenant_id) = '{tenantUpper}'
                      AND upper(so.tenant_id) = '{tenantUpper}'
                      AND so.status IN ('Confirmed', 'Completed')
                    GROUP BY soi.product_id
                )
                SELECT
                    p.id AS product_id,
                    p.sku AS sku,
                    p.name AS product_name,
                    p.category AS category,
                    p.unit AS unit,
                    COALESCE(inv.qty_available, 0.0) AS qty_available,
                    COALESCE(sa.qty_sold_14d, 0.0) AS qty_sold_14d,
                    COALESCE(sa.qty_sold_30d, 0.0) AS qty_sold_30d,
                    COALESCE(sa.qty_sold_60d, 0.0) AS qty_sold_60d,
                    ROUND(COALESCE(sa.qty_sold_14d, 0.0) / 14.0, 4) AS avg_daily_sales_14d,
                    CASE
                        WHEN COALESCE(sa.qty_sold_14d, 0.0) > 0.0
                        THEN ROUND(COALESCE(inv.qty_available, 0.0) / (sa.qty_sold_14d / 14.0), 1)
                        ELSE NULL
                    END AS estimated_days_remaining,
                    sa.last_sold_date AS last_sold_date,
                    CAST(p.reorder_point AS REAL) AS reorder_point,
                    p.lead_time_days AS lead_time_days
                FROM products p
                LEFT JOIN inv_agg inv ON inv.product_id = p.id
                LEFT JOIN sales_agg sa ON sa.product_id = p.id
                WHERE upper(p.tenant_id) = '{tenantUpper}';
                """);
        }

        if (allowedViews.Contains(AnalyticalViewNames.VwArAging))
        {
            statements.Add($"""
                CREATE TEMP VIEW temp.vw_ar_aging AS
                SELECT
                    i.id AS invoice_id,
                    i.invoice_no AS invoice_no,
                    c.id AS customer_id,
                    c.code AS customer_code,
                    c.name AS customer_name,
                    c.segment AS customer_segment,
                    i.issue_date AS issue_date,
                    i.due_date AS due_date,
                    i.status AS status,
                    ROUND(CAST(i.total_amount AS REAL), 2) AS total_amount,
                    ROUND(CAST(i.paid_amount AS REAL), 2) AS paid_amount,
                    ROUND(CAST(i.total_amount AS REAL) - CAST(i.paid_amount AS REAL), 2) AS outstanding_amount,
                    CASE
                        WHEN i.due_date < date('now')
                        THEN CAST(julianday(date('now')) - julianday(i.due_date) AS INTEGER)
                        ELSE 0
                    END AS days_overdue,
                    CASE
                        WHEN i.due_date >= date('now') THEN 'Current'
                        WHEN (julianday(date('now')) - julianday(i.due_date)) <= 30 THEN '1-30 days'
                        WHEN (julianday(date('now')) - julianday(i.due_date)) <= 60 THEN '31-60 days'
                        WHEN (julianday(date('now')) - julianday(i.due_date)) <= 90 THEN '61-90 days'
                        ELSE '90+ days'
                    END AS aging_bucket
                FROM invoices i
                INNER JOIN customers c ON c.id = i.customer_id
                WHERE upper(i.tenant_id) = '{tenantUpper}'
                  AND upper(c.tenant_id) = '{tenantUpper}'
                  AND i.status IN ('Unpaid', 'PartiallyPaid', 'Overdue')
                  AND (CAST(i.total_amount AS REAL) - CAST(i.paid_amount AS REAL)) > 0.0;
                """);
        }

        if (allowedViews.Contains(AnalyticalViewNames.VwContractsStatus))
        {
            statements.Add($"""
                CREATE TEMP VIEW temp.vw_contracts_status AS
                SELECT
                    c.id AS contract_id,
                    c.contract_no AS contract_no,
                    c.title AS title,
                    c.counterparty_type AS counterparty_type,
                    c.counterparty_name AS counterparty_name,
                    c.counterparty_email AS counterparty_email,
                    c.start_date AS start_date,
                    c.end_date AS end_date,
                    ROUND(CAST(c.contract_value AS REAL), 2) AS contract_value,
                    c.status AS status,
                    CAST(julianday(c.end_date) - julianday(date('now')) AS INTEGER) AS days_until_expiry,
                    c.document_id AS document_id
                FROM contracts c
                WHERE upper(c.tenant_id) = '{tenantUpper}';
                """);
        }

        if (allowedViews.Contains(AnalyticalViewNames.VwSalesByRep))
        {
            statements.Add($"""
                CREATE TEMP VIEW temp.vw_sales_by_rep AS
                SELECT
                    so.sales_rep_id AS sales_rep_id,
                    so.order_date AS order_date,
                    CAST(COUNT(*) AS INTEGER) AS order_count,
                    ROUND(COALESCE(SUM(CAST(so.total_amount AS REAL)), 0.0), 2) AS total_revenue,
                    ROUND(COALESCE(SUM(CAST(so.total_cost AS REAL)), 0.0), 2) AS total_cost,
                    ROUND(COALESCE(SUM(CAST(so.total_amount AS REAL) - CAST(so.total_cost AS REAL)), 0.0), 2) AS gross_profit
                FROM sales_orders so
                WHERE upper(so.tenant_id) = '{tenantUpper}'
                  AND so.status IN ('Confirmed', 'Completed')
                GROUP BY so.sales_rep_id, so.order_date;
                """);
        }

        if (allowedViews.Contains(AnalyticalViewNames.VwMySalesOrders))
        {
            statements.Add($"""
                CREATE TEMP VIEW temp.vw_my_sales_orders AS
                SELECT
                    so.id AS order_id,
                    so.order_no AS order_no,
                    so.order_date AS order_date,
                    so.sales_rep_id AS sales_rep_id,
                    c.id AS customer_id,
                    c.name AS customer_name,
                    w.id AS warehouse_id,
                    w.name AS warehouse_name,
                    so.status AS status,
                    so.origin AS origin,
                    ROUND(CAST(so.subtotal AS REAL), 2) AS subtotal,
                    ROUND(CAST(so.discount_amount AS REAL), 2) AS discount_amount,
                    ROUND(CAST(so.tax_amount AS REAL), 2) AS tax_amount,
                    ROUND(CAST(so.total_amount AS REAL), 2) AS total_amount
                FROM sales_orders so
                INNER JOIN customers c ON c.id = so.customer_id
                INNER JOIN warehouses w ON w.id = so.warehouse_id
                WHERE upper(so.tenant_id) = '{tenantUpper}'
                  AND upper(c.tenant_id) = '{tenantUpper}'
                  AND upper(w.tenant_id) = '{tenantUpper}'
                  AND {userPredicate};
                """);
        }

        if (allowedViews.Contains(AnalyticalViewNames.VwProductCatalogStock))
        {
            statements.Add($"""
                CREATE TEMP VIEW temp.vw_product_catalog_stock AS
                SELECT
                    p.id AS product_id,
                    p.sku AS sku,
                    p.name AS product_name,
                    p.category AS category,
                    p.unit AS unit,
                    ROUND(CAST(p.sale_price AS REAL), 2) AS sale_price,
                    ROUND(COALESCE(SUM(CAST(ib.qty_on_hand AS REAL) - CAST(ib.qty_reserved AS REAL)), 0.0), 4) AS qty_available,
                    p.is_active AS is_active
                FROM products p
                LEFT JOIN inventory_balances ib ON ib.product_id = p.id AND upper(ib.tenant_id) = '{tenantUpper}'
                WHERE upper(p.tenant_id) = '{tenantUpper}'
                GROUP BY p.id, p.sku, p.name, p.category, p.unit, p.sale_price, p.is_active;
                """);
        }

        return string.Join("\n", statements);
    }

    private static async Task<(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows)> ReadAllRowsAsync(
        DbDataReader reader,
        CancellationToken ct)
    {
        var fieldCount = reader.FieldCount;
        var columns = new string[fieldCount];
        for (var i = 0; i < fieldCount; i++)
        {
            columns[i] = reader.GetName(i);
        }

        var rows = new List<IReadOnlyDictionary<string, object?>>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = new Dictionary<string, object?>(fieldCount, StringComparer.Ordinal);
            for (var i = 0; i < fieldCount; i++)
            {
                row[columns[i]] = await reader.IsDBNullAsync(i, ct).ConfigureAwait(false)
                    ? null
                    : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return (columns, rows);
    }

    private (SqlFailureKind Kind, bool Retryable, string Message) ClassifyFailure(
        Exception ex,
        CancellationToken outerCt)
        => ClassifyExecutionFailure(ex, _timeoutMs, outerCt);

    public static (SqlFailureKind Kind, bool Retryable, string Message) ClassifyExecutionFailure(
        Exception ex,
        int timeoutMs,
        CancellationToken outerCt = default)
    {
        if (ex is TimeoutException || (ex is OperationCanceledException && !outerCt.IsCancellationRequested))
        {
            return (SqlFailureKind.Timeout, false, $"SQL query exceeded the {timeoutMs}ms execution timeout.");
        }

        if (ex is PostgresException pgEx)
        {
            if (string.Equals(pgEx.SqlState, "57014", StringComparison.Ordinal))
            {
                return (SqlFailureKind.Timeout, false, pgEx.MessageText);
            }

            if (string.Equals(pgEx.SqlState, "42501", StringComparison.Ordinal))
            {
                return (SqlFailureKind.PermissionOrSecurityError, false, pgEx.MessageText);
            }

            if (pgEx.SqlState is "42601" or "42703" or "42702" or "42883" or "42804" or "42803" or "42P10" or "42P01" or "22P02")
            {
                return (SqlFailureKind.SyntaxOrColumnError, true, pgEx.MessageText);
            }

            return (SqlFailureKind.ExecutionError, false, pgEx.MessageText);
        }

        // Handle SQLite / generic DbException without introducing a hard package dependency on Microsoft.Data.Sqlite in AiAgent.
        if (ex is DbException dbEx)
        {
            var msg = dbEx.Message ?? "SQL execution error.";
            if (msg.Contains("interrupted", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("timed out", StringComparison.OrdinalIgnoreCase))
            {
                return (SqlFailureKind.Timeout, false, msg);
            }

            if (msg.Contains("no such column", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("syntax error", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("no such function", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("ambiguous column", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("misuse of aggregate", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("no such table", StringComparison.OrdinalIgnoreCase))
            {
                return (SqlFailureKind.SyntaxOrColumnError, true, msg);
            }

            return (SqlFailureKind.ExecutionError, false, msg);
        }

        return (SqlFailureKind.ExecutionError, false, ex.Message);
    }

    private int CommandTimeoutSeconds()
        => Math.Max(1, (int)Math.Ceiling(_timeoutMs / 1000.0));

    private static long ElapsedMs(long startedTimestamp)
        => (long)Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds;

    private static SqlExecutionResult BlockedResult(string reason, long latencyMs)
        => new(
            Array.Empty<string>(),
            Array.Empty<IReadOnlyDictionary<string, object?>>(),
            0,
            false,
            null,
            latencyMs,
            AiQueryLogStatuses.GuardrailBlocked,
            reason,
            false,
            SqlFailureKind.GuardrailRejected);

    private async Task LogAttemptAsync(
        Guid tenantId,
        Guid? userId,
        string workspaceRole,
        string dbRole,
        string naturalQuestion,
        string generatedSql,
        string? executedSql,
        string status,
        string? errorMessage,
        int rowCount,
        long latencyMs,
        CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow();
        var truncatedRole = workspaceRole.Length > 50 ? workspaceRole[..50] : workspaceRole;
        var truncatedError = errorMessage is { Length: > 2000 }
            ? errorMessage[..2000]
            : errorMessage;

        await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            _db.AiQueryLogs.Add(new AiQueryLog
            {
                TenantId = tenantId,
                UserId = userId,
                WorkspaceRole = truncatedRole,
                DbRole = dbRole,
                NaturalQuestion = naturalQuestion,
                GeneratedSql = generatedSql,
                ExecutedSql = executedSql,
                Status = status,
                ErrorMessage = truncatedError,
                RowCount = rowCount,
                LatencyMs = latencyMs,
                CreatedAt = now,
                UpdatedAt = now
            });

            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }
}

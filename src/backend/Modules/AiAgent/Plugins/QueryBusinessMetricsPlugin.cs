using System.ComponentModel;
using System.Text.Json;
using Microsoft.SemanticKernel;
using SmeAssistant.Modules.AiAgent.Contracts;
using SmeAssistant.Modules.AiAgent.Domain;
using SmeAssistant.Modules.AiAgent.Sql;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.AiAgent.Plugins;

/// <summary>
/// Semantic Kernel plugin for role-scoped Text-to-SQL execution with a hard cap of 1 syntax self-correction retry
/// and zero retries on guardrail-blocked queries.
/// </summary>
public sealed class QueryBusinessMetricsPlugin
{
    public const int MaxSyntaxRetries = 1;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ISafeTextToSqlExecutor _sqlExecutor;
    private readonly ISemanticViewRegistry _viewRegistry;
    private readonly ITenantContext _tenantContext;
    private readonly AgentTurnCollector? _collector;

    private int _syntaxRetriesUsed;
    private bool _retryBudgetExhausted;
    private bool _awaitingSyntaxRetry;

    public QueryBusinessMetricsPlugin(
        ISafeTextToSqlExecutor sqlExecutor,
        ISemanticViewRegistry viewRegistry,
        ITenantContext tenantContext,
        AgentTurnCollector? collector = null)
    {
        ArgumentNullException.ThrowIfNull(sqlExecutor);
        ArgumentNullException.ThrowIfNull(viewRegistry);
        ArgumentNullException.ThrowIfNull(tenantContext);

        _sqlExecutor = sqlExecutor;
        _viewRegistry = viewRegistry;
        _tenantContext = tenantContext;
        _collector = collector;
    }

    [KernelFunction("query_business_metrics")]
    [Description("Thực thi câu lệnh PostgreSQL SELECT/WITH chỉ đọc trên các Analytical Views được cấp phép để lấy số liệu doanh thu, lợi nhuận, tồn kho, công nợ, hợp đồng và đơn hàng.")]
    public async Task<string> QueryAsync(
        [Description("Câu hỏi nghiệp vụ bằng tiếng Việt")] string naturalQuestion,
        [Description("Câu lệnh PostgreSQL SELECT hoặc WITH chỉ đọc trên các vw_* được phép")] string sql,
        CancellationToken ct = default)
    {
        if (_retryBudgetExhausted)
        {
            return JsonSerializer.Serialize(new
            {
                status = AiQueryLogStatuses.ExecutionFailed,
                canRetry = false,
                retryAttemptsUsed = _syntaxRetriesUsed,
                maxRetries = MaxSyntaxRetries,
                error = "Đã hết lượt tự sửa lỗi SQL (tối đa 1 lần thử lại cho mỗi lượt)."
            }, JsonOptions);
        }

        if (_awaitingSyntaxRetry)
        {
            _syntaxRetriesUsed++;
            _awaitingSyntaxRetry = false;
        }

        var result = await _sqlExecutor.ExecuteAsync(naturalQuestion, sql, ct).ConfigureAwait(false);

        if (string.Equals(result.Status, AiQueryLogStatuses.Succeeded, StringComparison.Ordinal))
        {
            var executedSql = result.ExecutedSql ?? sql;
            _collector?.SetTableAndSql(new TableAndSqlPayload(
                executedSql,
                result.Columns,
                result.Rows,
                result.RowCount,
                result.WasTruncated,
                result.LatencyMs));

            return JsonSerializer.Serialize(new
            {
                status = result.Status,
                canRetry = false,
                executedSql,
                columns = result.Columns,
                rows = result.Rows,
                rowCount = result.RowCount,
                wasTruncated = result.WasTruncated,
                latencyMs = result.LatencyMs
            }, JsonOptions);
        }

        // Guardrail rejections are NEVER retryable.
        if (string.Equals(result.Status, AiQueryLogStatuses.GuardrailBlocked, StringComparison.Ordinal) ||
            result.FailureKind == SqlFailureKind.GuardrailRejected ||
            !result.IsRetryableSyntaxError)
        {
            return JsonSerializer.Serialize(new
            {
                status = result.Status,
                failureKind = result.FailureKind.ToString(),
                canRetry = false,
                error = result.ErrorMessage ?? "Truy vấn SQL bị từ chối hoặc thất bại."
            }, JsonOptions);
        }

        // Retryable syntax/column error: allow at most 1 automatic retry.
        if (_syntaxRetriesUsed < MaxSyntaxRetries)
        {
            _awaitingSyntaxRetry = true;
            var allowedViews = string.IsNullOrWhiteSpace(_tenantContext.WorkspaceRole)
                ? Array.Empty<string>()
                : _viewRegistry.GetAllowedViews(_tenantContext.WorkspaceRole).OrderBy(v => v, StringComparer.Ordinal).ToArray();

            return JsonSerializer.Serialize(new
            {
                status = "RetryableSyntaxError",
                failureKind = result.FailureKind.ToString(),
                canRetry = true,
                retryAttemptsUsed = _syntaxRetriesUsed,
                maxRetries = MaxSyntaxRetries,
                allowedViews,
                error = result.ErrorMessage,
                instruction = "Hãy sửa lại cú pháp hoặc tên cột SQL dựa trên các view được phép và gọi lại query_business_metrics tối đa 1 lần."
            }, JsonOptions);
        }

        _retryBudgetExhausted = true;
        return JsonSerializer.Serialize(new
        {
            status = "SyntaxRetryExhausted",
            failureKind = result.FailureKind.ToString(),
            canRetry = false,
            retryAttemptsUsed = _syntaxRetriesUsed,
            maxRetries = MaxSyntaxRetries,
            error = result.ErrorMessage ?? "Đã hết lượt tự sửa lỗi SQL."
        }, JsonOptions);
    }
}

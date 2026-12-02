using System.ComponentModel;
using System.Text.Json;
using Microsoft.SemanticKernel;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.AiAgent.Plugins;

/// <summary>
/// Semantic Kernel plugin that queries active role-scoped anomalies for the current tenant.
/// </summary>
public sealed class GetActiveAnomaliesPlugin
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IAnomalyQueryService _anomalyQueryService;
    private readonly ITenantContext _tenantContext;

    public GetActiveAnomaliesPlugin(
        IAnomalyQueryService anomalyQueryService,
        ITenantContext tenantContext)
    {
        ArgumentNullException.ThrowIfNull(anomalyQueryService);
        ArgumentNullException.ThrowIfNull(tenantContext);

        _anomalyQueryService = anomalyQueryService;
        _tenantContext = tenantContext;
    }

    [KernelFunction("get_active_anomalies")]
    [Description("Lấy danh sách các cảnh báo bất thường đang mở (tồn kho thấp, công nợ quá hạn, hợp đồng sắp hết hạn, biên lợi nhuận bất thường) theo đúng vai trò người dùng.")]
    public async Task<string> GetActiveAnomaliesAsync(CancellationToken ct = default)
    {
        if (!_tenantContext.TenantId.HasValue || string.IsNullOrWhiteSpace(_tenantContext.WorkspaceRole))
        {
            return JsonSerializer.Serialize(new
            {
                isSuccess = false,
                error = "Thiếu ngữ cảnh doanh nghiệp hoặc vai trò người dùng."
            }, JsonOptions);
        }

        var anomalies = await _anomalyQueryService.GetActiveAnomaliesAsync(
            _tenantContext.TenantId.Value,
            _tenantContext.WorkspaceRole,
            ct).ConfigureAwait(false);

        return JsonSerializer.Serialize(new
        {
            isSuccess = true,
            count = anomalies.Count,
            anomalies
        }, JsonOptions);
    }
}

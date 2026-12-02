using System.ComponentModel;
using System.Text.Json;
using Microsoft.SemanticKernel;
using SmeAssistant.Modules.AiAgent.Contracts;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.AiAgent.Plugins;

/// <summary>
/// Semantic Kernel plugin that enqueues human-in-the-loop action proposals (always PendingApproval).
/// Never performs direct ERP mutations or external email sends.
/// </summary>
public sealed class CreateActionProposalPlugin
{
    public static readonly IReadOnlyDictionary<string, string> AllowedActionTypes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["CreatePurchaseRequest"] = "CreatePurchaseRequest",
            ["SendDebtReminderEmail"] = "SendDebtReminderEmail",
            ["SendContractRenewalEmail"] = "SendContractRenewalEmail",
            ["GenerateAndSendReport"] = "GenerateAndSendReport"
        };

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IApprovalQueueService _approvalQueueService;
    private readonly ITenantContext _tenantContext;
    private readonly AgentTurnCollector? _collector;

    public CreateActionProposalPlugin(
        IApprovalQueueService approvalQueueService,
        ITenantContext tenantContext,
        AgentTurnCollector? collector = null)
    {
        ArgumentNullException.ThrowIfNull(approvalQueueService);
        ArgumentNullException.ThrowIfNull(tenantContext);

        _approvalQueueService = approvalQueueService;
        _tenantContext = tenantContext;
        _collector = collector;
    }

    [KernelFunction("create_action_proposal")]
    [Description("Tạo đề xuất hành động chờ con người phê duyệt (trạng thái PendingApproval). Chỉ hỗ trợ actionType: CreatePurchaseRequest, SendDebtReminderEmail, SendContractRenewalEmail, GenerateAndSendReport.")]
    public async Task<string> CreateProposalAsync(
        [Description("Loại hành động: CreatePurchaseRequest | SendDebtReminderEmail | SendContractRenewalEmail | GenerateAndSendReport")] string actionType,
        [Description("Tiêu đề đề xuất ngắn gọn")] string title,
        [Description("Tóm tắt lý do và nội dung đề xuất")] string summary,
        [Description("Dữ liệu chi tiết dạng chuỗi JSON hợp lệ")] string payloadJson,
        CancellationToken ct = default)
    {
        if (!_tenantContext.TenantId.HasValue)
        {
            return FailureJson("TENANT_CONTEXT_MISSING", "Thiếu ngữ cảnh doanh nghiệp.");
        }

        if (string.IsNullOrWhiteSpace(actionType) ||
            !AllowedActionTypes.TryGetValue(actionType.Trim(), out var canonicalActionType))
        {
            return FailureJson(
                "INVALID_ACTION_TYPE",
                $"actionType '{actionType}' không được hỗ trợ. Chỉ chấp nhận: CreatePurchaseRequest, SendDebtReminderEmail, SendContractRenewalEmail, GenerateAndSendReport.");
        }

        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(summary))
        {
            return FailureJson("INVALID_PROPOSAL_FIELDS", "Tiêu đề (title) và tóm tắt (summary) không được để trống.");
        }

        var normalizedPayload = string.IsNullOrWhiteSpace(payloadJson) ? "{}" : payloadJson.Trim();
        try
        {
            using var _ = JsonDocument.Parse(normalizedPayload);
        }
        catch (JsonException)
        {
            return FailureJson("INVALID_PAYLOAD_JSON", "payloadJson phải là một chuỗi JSON hợp lệ.");
        }

        var request = new CreateProposalRequest(
            _tenantContext.TenantId.Value,
            canonicalActionType,
            title.Trim(),
            summary.Trim(),
            normalizedPayload,
            Source: "AiAgent",
            SourceReferenceId: null,
            RequestedByUserId: _tenantContext.UserId);

        var result = await _approvalQueueService.CreateProposalAsync(request, ct).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return FailureJson(result.ErrorCode ?? "PROPOSAL_FAILED", result.ErrorMessage ?? "Không thể tạo đề xuất hành động.");
        }

        var payload = new ProposalPayload(
            result.Value,
            canonicalActionType,
            request.Title,
            request.Summary,
            "PendingApproval");

        _collector?.SetProposal(payload);

        return JsonSerializer.Serialize(new
        {
            isSuccess = true,
            proposalId = payload.ProposalId,
            actionType = payload.ActionType,
            title = payload.Title,
            summary = payload.Summary,
            status = payload.Status
        }, JsonOptions);
    }

    private static string FailureJson(string errorCode, string errorMessage)
        => JsonSerializer.Serialize(new
        {
            isSuccess = false,
            errorCode,
            errorMessage
        }, JsonOptions);
}

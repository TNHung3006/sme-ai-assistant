using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.SemanticKernel;
using SmeAssistant.Api.Extensions;
using SmeAssistant.Modules.AiAgent.Orchestration;
using SmeAssistant.Modules.AnomalyAutomation.Authorization;
using SmeAssistant.Modules.AnomalyAutomation.Contracts;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.Modules.AnomalyAutomation.Services;
using SmeAssistant.Modules.IdentityTenancy.Authorization;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Api.Endpoints;

public static class ApprovalEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapApprovalEndpoints(this IEndpointRouteBuilder app)
    {
        var approvals = app.MapGroup("/api/v1/approvals")
            .RequireAuthorization(PolicyNames.WorkspaceMember);

        approvals.MapGet("/", async (
            [FromQuery] string? status,
            [FromQuery] string? actionType,
            IApprovalWorkflowService workflow,
            CancellationToken ct) =>
            (await workflow.ListProposalsAsync(new ApprovalListFilter(status, actionType), ct).ConfigureAwait(false))
                .ToOkOrProblem());

        approvals.MapGet("/{id:guid}", async (
            Guid id,
            IApprovalWorkflowService workflow,
            CancellationToken ct) =>
            (await workflow.GetProposalAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem());

        approvals.MapPost("/{id:guid}/approve", async (
            Guid id,
            HttpContext httpContext,
            IApprovalWorkflowService workflow,
            CancellationToken ct) =>
        {
            var (editedDoc, parseError) = await TryExtractEditedPayloadAsync(httpContext, ct).ConfigureAwait(false);
            if (parseError is not null)
            {
                return parseError;
            }

            using (editedDoc)
            {
                return (await workflow.ApproveAsync(id, editedDoc, ct).ConfigureAwait(false)).ToOkOrProblem();
            }
        });

        approvals.MapPost("/{id:guid}/reject", async (
            Guid id,
            HttpContext httpContext,
            IApprovalWorkflowService workflow,
            CancellationToken ct) =>
        {
            var request = await TryReadOptionalJsonAsync<RejectProposalRequest>(httpContext, ct).ConfigureAwait(false);
            if (request is null || string.IsNullOrWhiteSpace(request.Reason))
            {
                return Results.Json(
                    new { code = "INVALID_REJECTION_REASON", message = "Rejection reason is required." },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            return (await workflow.RejectAsync(id, request.Reason, ct).ConfigureAwait(false)).ToOkOrProblem();
        });

        approvals.MapPost("/{id:guid}/retry", async (
            Guid id,
            HttpContext httpContext,
            IApprovalWorkflowService workflow,
            CancellationToken ct) =>
        {
            var (editedDoc, parseError) = await TryExtractEditedPayloadAsync(httpContext, ct).ConfigureAwait(false);
            if (parseError is not null)
            {
                return parseError;
            }

            using (editedDoc)
            {
                return (await workflow.RetryAsync(id, editedDoc, ct).ConfigureAwait(false)).ToOkOrProblem();
            }
        });

        approvals.MapPost("/{id:guid}/polish-draft", async (
            Guid id,
            HttpContext httpContext,
            IApprovalWorkflowService workflow,
            IQuotaService quotaService,
            IAgentLlmClient llmClient,
            ITenantContext tenantContext,
            TimeProvider timeProvider,
            CancellationToken ct) =>
        {
            if (!tenantContext.TenantId.HasValue || string.IsNullOrWhiteSpace(tenantContext.WorkspaceRole))
            {
                return Results.Json(
                    new { code = "TENANT_CONTEXT_MISSING", message = "Workspace tenant context is required." },
                    statusCode: StatusCodes.Status403Forbidden);
            }

            var proposalResult = await workflow.GetProposalAsync(id, ct).ConfigureAwait(false);
            if (proposalResult.IsFailure || proposalResult.Value is null)
            {
                return proposalResult.ToHttpProblem();
            }

            var proposal = proposalResult.Value;

            var allowedApproverRoles = proposal.RequiredApproverRole
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var canApprove = string.Equals(tenantContext.WorkspaceRole, WorkspaceRoles.Owner, StringComparison.Ordinal) ||
                             allowedApproverRoles.Any(r => string.Equals(r, tenantContext.WorkspaceRole, StringComparison.Ordinal));
            if (!canApprove)
            {
                return Results.Json(
                    new { code = "FORBIDDEN_ROLE", message = "Bạn không có quyền phê duyệt hoặc chỉnh sửa đề xuất này." },
                    statusCode: StatusCodes.Status403Forbidden);
            }

            if (proposal.ActionType is not (ActionTypes.SendDebtReminderEmail
                or ActionTypes.SendContractRenewalEmail
                or ActionTypes.GenerateAndSendReport))
            {
                return Results.Json(
                    new { code = "INVALID_ACTION_TYPE", message = "Chỉ hỗ trợ viết lại câu chữ cho đề xuất gửi email hoặc báo cáo." },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var now = timeProvider.GetUtcNow();
            if (string.Equals(proposal.Status, ActionProposalStatuses.Expired, StringComparison.Ordinal) ||
                (string.Equals(proposal.Status, ActionProposalStatuses.PendingApproval, StringComparison.Ordinal) && proposal.ExpiresAt <= now))
            {
                return Results.Json(
                    new { code = "PROPOSAL_EXPIRED", message = "Đề xuất đã hết hạn phê duyệt." },
                    statusCode: StatusCodes.Status409Conflict);
            }

            if (!string.Equals(proposal.Status, ActionProposalStatuses.PendingApproval, StringComparison.Ordinal))
            {
                return Results.Json(
                    new { code = "PROPOSAL_ALREADY_PROCESSED", message = $"Không thể viết lại câu chữ cho đề xuất ở trạng thái '{proposal.Status}'." },
                    statusCode: StatusCodes.Status409Conflict);
            }

            var quota = await quotaService.CheckAvailableAsync(tenantContext.TenantId.Value, ct).ConfigureAwait(false);
            if (!quota.IsAllowed)
            {
                return Results.Json(
                    new
                    {
                        code = "QUOTA_EXHAUSTED",
                        message = "Hạn mức token AI tháng này đã hết. Bạn vẫn có thể chỉnh sửa thủ công và phê duyệt bình thường."
                    },
                    statusCode: StatusCodes.Status429TooManyRequests);
            }

            var req = await TryReadOptionalJsonAsync<PolishDraftRequest>(httpContext, ct).ConfigureAwait(false);
            var (baseSubject, baseBody) = ExtractEmailSubjectAndBody(proposal, req?.Subject, req?.Body);
            var tone = string.IsNullOrWhiteSpace(req?.Tone) ? "lịch sự, chuyên nghiệp, súc tích" : req.Tone.Trim();

            var messages = new List<AgentLlmMessage>
            {
                new("system", "Bạn là trợ lý biên tập email doanh nghiệp SME Việt Nam. Chỉ trả về JSON hợp lệ với đúng 2 trường: {\"subject\": \"...\", \"body\": \"...\"}. Giữ nguyên mọi số liệu, mã hóa đơn, số hợp đồng và ngày tháng."),
                new("user", $"Hãy viết lại câu chữ email sau theo giọng văn {tone}, giữ nguyên thông tin:\nTiêu đề: {baseSubject}\nNội dung:\n{baseBody}")
            };

            var sb = new StringBuilder();
            var promptTokens = 0;
            var completionTokens = 0;
            var modelName = "offline-fallback";
            var llmFailed = false;

            try
            {
                await foreach (var chunk in llmClient.StreamTurnAsync(messages, new Kernel(), allowToolCalls: false, ct)
                                   .ConfigureAwait(false))
                {
                    if (!string.IsNullOrEmpty(chunk.TextDelta))
                    {
                        sb.Append(chunk.TextDelta);
                    }

                    promptTokens += chunk.PromptTokens;
                    completionTokens += chunk.CompletionTokens;
                    if (!string.IsNullOrWhiteSpace(chunk.ModelName))
                    {
                        modelName = chunk.ModelName;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                llmFailed = true;
                modelName = "fallback-on-error";
            }

            var usedFallback = llmFailed || string.Equals(modelName, "offline-fallback", StringComparison.OrdinalIgnoreCase);
            var (polishedSubject, polishedBody, parsedOk) = llmFailed
                ? (baseSubject.Trim(), baseBody, false)
                : TryParsePolishedJson(sb.ToString(), baseSubject, baseBody);

            if (!parsedOk)
            {
                usedFallback = true;
                polishedSubject = baseSubject.Trim();
                polishedBody = BuildCleanVietnameseFallback(baseBody);
            }

            if (!usedFallback && (promptTokens > 0 || completionTokens > 0))
            {
                await quotaService.RecordUsageAsync(new AiUsageRecord(
                    tenantContext.TenantId.Value,
                    tenantContext.UserId,
                    "PolishProposalDraft",
                    modelName,
                    promptTokens,
                    completionTokens,
                    0,
                    0m), ct).ConfigureAwait(false);
            }

            return Results.Ok(new PolishDraftResponse(
                proposal.Id,
                polishedSubject,
                polishedBody,
                modelName,
                usedFallback));
        }).RequireRateLimiting(RateLimitingPolicies.AiCopilotLimit);

        app.MapGet("/api/v1/audit-logs", async (
            [FromQuery] Guid? tenantId,
            [FromQuery] string? action,
            [FromQuery] string? entityType,
            [FromQuery] string? actorType,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            IAuditQueryService auditQuery,
            CancellationToken ct) =>
        {
            var filter = new AuditLogFilter(tenantId, action, entityType, actorType, page ?? 1, pageSize ?? 50);
            return (await auditQuery.ListLogsAsync(filter, ct).ConfigureAwait(false)).ToOkOrProblem();
        }).RequireAuthorization(AnomalyPolicyNames.AuditLogRead);

        return app;
    }

    private static async Task<(JsonDocument? Document, IResult? Error)> TryExtractEditedPayloadAsync(
        HttpContext httpContext,
        CancellationToken ct)
    {
        if (httpContext.Request.ContentLength is 0)
        {
            return (null, null);
        }

        if (string.IsNullOrWhiteSpace(httpContext.Request.ContentType) ||
            !httpContext.Request.ContentType.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            return (null, null);
        }

        ApproveProposalRequest? body;
        try
        {
            body = await httpContext.Request.ReadFromJsonAsync<ApproveProposalRequest>(JsonOptions, ct)
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return (null, Results.Json(
                new { code = "INVALID_PAYLOAD_JSON", message = "Request body must be valid JSON." },
                statusCode: StatusCodes.Status400BadRequest));
        }

        if (body is null)
        {
            return (null, null);
        }

        var candidate = body.EditedPayload ?? body.Payload;
        if (candidate.HasValue)
        {
            if (candidate.Value.ValueKind == JsonValueKind.Null)
            {
                return (null, null);
            }

            if (candidate.Value.ValueKind != JsonValueKind.Object)
            {
                return (null, Results.Json(
                    new { code = "INVALID_PAYLOAD_JSON", message = "editedPayload must be a JSON object." },
                    statusCode: StatusCodes.Status400BadRequest));
            }

            return (JsonDocument.Parse(candidate.Value.GetRawText()), null);
        }

        if (!string.IsNullOrWhiteSpace(body.PayloadJson))
        {
            try
            {
                var doc = JsonDocument.Parse(body.PayloadJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    doc.Dispose();
                    return (null, Results.Json(
                        new { code = "INVALID_PAYLOAD_JSON", message = "payloadJson must represent a JSON object." },
                        statusCode: StatusCodes.Status400BadRequest));
                }

                return (doc, null);
            }
            catch (JsonException)
            {
                return (null, Results.Json(
                    new { code = "INVALID_PAYLOAD_JSON", message = "payloadJson must be valid JSON." },
                    statusCode: StatusCodes.Status400BadRequest));
            }
        }

        return (null, null);
    }

    private static async Task<T?> TryReadOptionalJsonAsync<T>(HttpContext httpContext, CancellationToken ct)
    {
        if (httpContext.Request.ContentLength is 0)
        {
            return default;
        }

        if (string.IsNullOrWhiteSpace(httpContext.Request.ContentType) ||
            !httpContext.Request.ContentType.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            return default;
        }

        try
        {
            return await httpContext.Request.ReadFromJsonAsync<T>(JsonOptions, ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static (string Subject, string Body) ExtractEmailSubjectAndBody(
        ApprovalProposalDto proposal,
        string? overrideSubject,
        string? overrideBody)
    {
        string? payloadSubject = null;
        string? payloadBody = null;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(proposal.PayloadJson) ? "{}" : proposal.PayloadJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("subject", out var subjProp) && subjProp.ValueKind == JsonValueKind.String)
                {
                    payloadSubject = subjProp.GetString();
                }

                if (doc.RootElement.TryGetProperty("body", out var bodyProp) && bodyProp.ValueKind == JsonValueKind.String)
                {
                    payloadBody = bodyProp.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed JSON and fall back to proposal title/summary
        }

        var subject = !string.IsNullOrWhiteSpace(overrideSubject)
            ? overrideSubject.Trim()
            : (!string.IsNullOrWhiteSpace(payloadSubject) ? payloadSubject.Trim() : proposal.Title);

        var body = !string.IsNullOrWhiteSpace(overrideBody)
            ? overrideBody.Trim()
            : (!string.IsNullOrWhiteSpace(payloadBody) ? payloadBody.Trim() : proposal.Summary);

        return (subject, body);
    }

    private static (string Subject, string Body, bool ParsedOk) TryParsePolishedJson(
        string raw,
        string fallbackSubject,
        string fallbackBody)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (fallbackSubject, fallbackBody, false);
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var firstBrace = trimmed.IndexOf('{');
            var lastBrace = trimmed.LastIndexOf('}');
            if (firstBrace >= 0 && lastBrace > firstBrace)
            {
                trimmed = trimmed[firstBrace..(lastBrace + 1)];
            }
        }

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var subject = doc.RootElement.TryGetProperty("subject", out var s) && s.ValueKind == JsonValueKind.String
                    ? s.GetString()
                    : null;
                var body = doc.RootElement.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String
                    ? b.GetString()
                    : null;

                if (!string.IsNullOrWhiteSpace(subject) && !string.IsNullOrWhiteSpace(body))
                {
                    return (subject.Trim(), body.Trim(), true);
                }
            }
        }
        catch (JsonException)
        {
            // Offline or non-JSON text response -> fall back gracefully
        }

        return (fallbackSubject, fallbackBody, false);
    }

    private static string BuildCleanVietnameseFallback(string body)
    {
        var normalized = body.Trim();
        if (!normalized.StartsWith("Kính gửi", StringComparison.OrdinalIgnoreCase))
        {
            normalized = $"Kính gửi Quý đối tác/Quý khách hàng,\n\n{normalized}";
        }

        if (!normalized.Contains("Trân trọng", StringComparison.OrdinalIgnoreCase))
        {
            normalized = $"{normalized}\n\nXin chân thành cảm ơn và rất mong nhận được phản hồi từ Quý vị.\nTrân trọng.";
        }

        return normalized;
    }
}

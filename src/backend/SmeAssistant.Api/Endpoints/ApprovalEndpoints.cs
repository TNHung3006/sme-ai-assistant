using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using SmeAssistant.Modules.AnomalyAutomation.Authorization;
using SmeAssistant.Modules.AnomalyAutomation.Contracts;
using SmeAssistant.Modules.AnomalyAutomation.Services;
using SmeAssistant.Modules.IdentityTenancy.Authorization;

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
}

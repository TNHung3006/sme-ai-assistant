using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using SmeAssistant.Api.Extensions;
using SmeAssistant.Modules.AiAgent.Contracts;
using SmeAssistant.Modules.AiAgent.Orchestration;
using SmeAssistant.Modules.IdentityTenancy.Authorization;

namespace SmeAssistant.Api.Endpoints;

public static class CopilotChatEndpoints
{
    private static readonly JsonSerializerOptions SseJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static IEndpointRouteBuilder MapCopilotChatEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/copilot")
            .RequireAuthorization(PolicyNames.WorkspaceMember);

        group.MapPost("/sessions", async (
            HttpContext httpContext,
            IAgentOrchestrator orchestrator,
            CancellationToken ct) =>
        {
            var body = await TryReadOptionalJsonAsync<CreateChatSessionRequest>(httpContext, ct)
                .ConfigureAwait(false);
            var result = await orchestrator.CreateSessionAsync(body?.Title, ct).ConfigureAwait(false);
            return result.ToCreatedOrProblem(dto => $"/api/v1/copilot/sessions/{dto.Id}");
        });

        group.MapGet("/sessions", async (
            IAgentOrchestrator orchestrator,
            CancellationToken ct) =>
        {
            var result = await orchestrator.ListSessionsAsync(ct).ConfigureAwait(false);
            return result.ToOkOrProblem();
        });

        group.MapGet("/sessions/{sessionId:guid}/messages", async (
            Guid sessionId,
            IAgentOrchestrator orchestrator,
            CancellationToken ct) =>
        {
            var result = await orchestrator.GetSessionMessagesAsync(sessionId, ct).ConfigureAwait(false);
            return result.ToOkOrProblem();
        });

        group.MapPost("/sessions/{sessionId:guid}/messages/stream", async (
            Guid sessionId,
            SendChatMessageRequest request,
            HttpContext httpContext,
            IAgentOrchestrator orchestrator,
            CancellationToken ct) =>
        {
            var prompt = request.ResolvePrompt();
            if (string.IsNullOrWhiteSpace(prompt))
            {
                return Results.Json(
                    new { code = "EMPTY_PROMPT", message = "Nội dung câu hỏi không được để trống." },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var sessionCheck = await orchestrator.EnsureSessionAccessibleAsync(sessionId, ct).ConfigureAwait(false);
            if (sessionCheck.IsFailure)
            {
                return sessionCheck.ToHttpProblem();
            }

            var response = httpContext.Response;
            response.StatusCode = StatusCodes.Status200OK;
            response.Headers.ContentType = "text/event-stream; charset=utf-8";
            response.Headers.CacheControl = "no-cache";
            response.Headers.Connection = "keep-alive";
            response.Headers["X-Accel-Buffering"] = "no";

            var emittedError = false;
            try
            {
                await foreach (var evt in orchestrator.StreamReplyAsync(sessionId, prompt, ct).ConfigureAwait(false))
                {
                    if (string.Equals(evt.EventType, AgentStreamEventTypes.Error, StringComparison.Ordinal))
                    {
                        emittedError = true;
                    }

                    await WriteSseEventAsync(response, evt, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || httpContext.RequestAborted.IsCancellationRequested)
            {
                // Client disconnected or request cancelled; exit SSE stream cleanly.
            }
            catch (Exception)
            {
                if (!emittedError && !httpContext.RequestAborted.IsCancellationRequested)
                {
                    var errorEvt = new AgentStreamEvent(
                        AgentStreamEventTypes.Error,
                        new AgentErrorPayload(
                            "STREAM_FAILED",
                            "Đã xảy ra lỗi khi xử lý phản hồi từ trợ lý AI. Vui lòng thử lại."));
                    await WriteSseEventAsync(response, errorEvt, CancellationToken.None).ConfigureAwait(false);
                }
            }

            return Results.Empty;
        }).RequireRateLimiting(RateLimitingPolicies.AiCopilotLimit);

        return app;
    }

    private static async Task WriteSseEventAsync(HttpResponse response, AgentStreamEvent evt, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(evt.Payload, SseJsonOptions);
        var frame = $"event: {evt.EventType}\ndata: {json}\n\n";
        var bytes = Encoding.UTF8.GetBytes(frame);
        await response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
        await response.Body.FlushAsync(ct).ConfigureAwait(false);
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
            return await httpContext.Request.ReadFromJsonAsync<T>(SseJsonOptions, ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return default;
        }
    }
}

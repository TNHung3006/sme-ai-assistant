using Microsoft.SemanticKernel;

namespace SmeAssistant.Modules.AiAgent.Orchestration;

public sealed record AgentLlmMessage(
    string Role,
    string? Content,
    string? ToolCallId = null,
    string? ToolName = null,
    IReadOnlyList<AgentToolCallRequest>? ToolCalls = null);

public sealed record AgentToolCallRequest(
    string CallId,
    string PluginName,
    string FunctionName,
    IReadOnlyDictionary<string, object?> Arguments);

public sealed record AgentLlmStreamChunk(
    string? TextDelta = null,
    IReadOnlyList<AgentToolCallRequest>? ToolCalls = null,
    int PromptTokens = 0,
    int CompletionTokens = 0,
    string? ModelName = null);

public interface IAgentLlmClient
{
    IAsyncEnumerable<AgentLlmStreamChunk> StreamTurnAsync(
        IReadOnlyList<AgentLlmMessage> messages,
        Kernel kernel,
        bool allowToolCalls,
        CancellationToken ct = default);
}

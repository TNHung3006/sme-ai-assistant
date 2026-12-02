using System.ClientModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;
using OpenAI;

namespace SmeAssistant.Modules.AiAgent.Orchestration;

/// <summary>
/// Production Semantic Kernel LLM client targeting any OpenAI-compatible chat completions endpoint.
/// Uses FunctionChoiceBehavior.Auto(autoInvoke: false) so AgentOrchestrator retains full control
/// over the 5-iteration tool budget, SSE status/artifact emission, and 1-retry SQL cap.
/// </summary>
public sealed class SemanticKernelAgentLlmClient : IAgentLlmClient
{
    private readonly IChatCompletionService _chatService;
    private readonly string _modelName;

    public SemanticKernelAgentLlmClient(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var endpoint = configuration["Ai:ChatEndpoint"] ?? configuration["Ai:LlmEndpoint"];
        var apiKey = configuration["Ai:ChatApiKey"] ?? configuration["Ai:LlmApiKey"];
        _modelName = configuration["Ai:ChatModel"] ?? configuration["Ai:LlmModel"] ?? "gpt-4o-mini";

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Ai:ChatApiKey (or Ai:LlmApiKey) must be configured for SemanticKernelAgentLlmClient.");
        }

        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            var normalizedBase = NormalizeBaseEndpoint(endpoint);
            var openAiClient = new OpenAIClient(
                new ApiKeyCredential(apiKey),
                new OpenAIClientOptions { Endpoint = new Uri(normalizedBase, UriKind.Absolute) });
            _chatService = new OpenAIChatCompletionService(_modelName, openAiClient);
        }
        else
        {
            _chatService = new OpenAIChatCompletionService(_modelName, apiKey);
        }
    }

    public async IAsyncEnumerable<AgentLlmStreamChunk> StreamTurnAsync(
        IReadOnlyList<AgentLlmMessage> messages,
        Kernel kernel,
        bool allowToolCalls,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var history = BuildChatHistory(messages);
        var settings = new OpenAIPromptExecutionSettings
        {
            Temperature = 0.2,
            FunctionChoiceBehavior = allowToolCalls
                ? FunctionChoiceBehavior.Auto(autoInvoke: false)
                : FunctionChoiceBehavior.None()
        };

        var pendingToolCalls = new Dictionary<int, PendingToolCall>();
        var lastToolIndex = 0;

        await foreach (var update in _chatService.GetStreamingChatMessageContentsAsync(history, settings, kernel, ct)
                           .ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(update.Content))
            {
                yield return new AgentLlmStreamChunk(
                    TextDelta: update.Content,
                    ModelName: update.ModelId ?? _modelName);
            }

            foreach (var item in update.Items)
            {
                if (item is StreamingFunctionCallUpdateContent fnUpdate)
                {
                    var idx = fnUpdate.CallId is not null
                        ? FindOrCreateByCallId(pendingToolCalls, fnUpdate.CallId, ref lastToolIndex)
                        : lastToolIndex;

                    if (!pendingToolCalls.TryGetValue(idx, out var pending))
                    {
                        pending = new PendingToolCall();
                        pendingToolCalls[idx] = pending;
                    }

                    if (!string.IsNullOrEmpty(fnUpdate.CallId))
                    {
                        pending.CallId = fnUpdate.CallId;
                    }

                    if (!string.IsNullOrEmpty(fnUpdate.Name))
                    {
                        var dashIndex = fnUpdate.Name.IndexOf('-', StringComparison.Ordinal);
                        if (dashIndex > 0 && dashIndex < fnUpdate.Name.Length - 1)
                        {
                            pending.PluginName = fnUpdate.Name[..dashIndex];
                            pending.Name = fnUpdate.Name[(dashIndex + 1)..];
                        }
                        else
                        {
                            pending.Name = fnUpdate.Name;
                        }
                    }

                    if (!string.IsNullOrEmpty(fnUpdate.Arguments))
                    {
                        pending.ArgumentsJson.Append(fnUpdate.Arguments);
                    }
                }
            }
        }

        if (pendingToolCalls.Count > 0)
        {
            var calls = pendingToolCalls
                .OrderBy(kv => kv.Key)
                .Select(kv => kv.Value.ToToolCallRequest())
                .Where(c => !string.IsNullOrWhiteSpace(c.FunctionName))
                .ToList();

            if (calls.Count > 0)
            {
                yield return new AgentLlmStreamChunk(
                    ToolCalls: calls,
                    ModelName: _modelName);
            }
        }
    }

    private static ChatHistory BuildChatHistory(IReadOnlyList<AgentLlmMessage> messages)
    {
        var history = new ChatHistory();
        foreach (var msg in messages)
        {
            switch (msg.Role)
            {
                case "system":
                    history.AddSystemMessage(msg.Content ?? string.Empty);
                    break;
                case "user":
                    history.AddUserMessage(msg.Content ?? string.Empty);
                    break;
                case "assistant":
                    var assistantContent = new ChatMessageContent(AuthorRole.Assistant, msg.Content ?? string.Empty);
                    if (msg.ToolCalls is { Count: > 0 })
                    {
                        foreach (var tc in msg.ToolCalls)
                        {
                            var args = new KernelArguments();
                            foreach (var kv in tc.Arguments)
                            {
                                args[kv.Key] = kv.Value;
                            }
                            assistantContent.Items.Add(new FunctionCallContent(tc.FunctionName, tc.PluginName, tc.CallId, args));
                        }
                    }
                    history.Add(assistantContent);
                    break;
                case "tool":
                    var toolResult = new ChatMessageContent(AuthorRole.Tool, msg.Content ?? string.Empty);
                    toolResult.Items.Add(new FunctionResultContent(
                        msg.ToolName ?? string.Empty,
                        pluginName: null,
                        callId: msg.ToolCallId ?? string.Empty,
                        result: msg.Content ?? string.Empty));
                    history.Add(toolResult);
                    break;
            }
        }

        return history;
    }

    private static string NormalizeBaseEndpoint(string endpoint)
    {
        var trimmed = endpoint.Trim().TrimEnd('/');
        const string suffix = "/chat/completions";
        if (trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^suffix.Length];
        }

        return trimmed;
    }

    private static int FindOrCreateByCallId(
        Dictionary<int, PendingToolCall> map,
        string callId,
        ref int lastIndex)
    {
        foreach (var (idx, item) in map)
        {
            if (string.Equals(item.CallId, callId, StringComparison.Ordinal))
            {
                lastIndex = idx;
                return idx;
            }
        }

        var nextIdx = map.Count == 0 ? 0 : map.Keys.Max() + 1;
        lastIndex = nextIdx;
        return nextIdx;
    }

    private sealed class PendingToolCall
    {
        public string CallId { get; set; } = string.Empty;
        public string PluginName { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public StringBuilder ArgumentsJson { get; } = new();

        public AgentToolCallRequest ToToolCallRequest()
        {
            var argsDict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            var rawJson = ArgumentsJson.ToString().Trim();
            if (!string.IsNullOrEmpty(rawJson))
            {
                try
                {
                    using var doc = JsonDocument.Parse(rawJson);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            argsDict[prop.Name] = prop.Value.Clone();
                        }
                    }
                }
                catch (JsonException)
                {
                    // Invalid JSON arguments from model will trigger graceful plugin parameter error.
                }
            }

            var callId = string.IsNullOrWhiteSpace(CallId) ? Guid.NewGuid().ToString("N") : CallId;
            return new AgentToolCallRequest(callId, PluginName, Name, argsDict);
        }
    }
}

/// <summary>
/// Offline fallback LLM client used only when Ai:ChatApiKey is not configured in Development.
/// </summary>
public sealed class DeterministicOfflineAgentLlmClient : IAgentLlmClient
{
    public async IAsyncEnumerable<AgentLlmStreamChunk> StreamTurnAsync(
        IReadOnlyList<AgentLlmMessage> messages,
        Kernel kernel,
        bool allowToolCalls,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return new AgentLlmStreamChunk(
            TextDelta: "Trợ lý AI đang ở chế độ ngoại tuyến (chưa cấu hình khóa API LLM). Vui lòng cấu hình Ai:ChatApiKey để kích hoạt suy luận trực tuyến.",
            PromptTokens: 20,
            CompletionTokens: 25,
            ModelName: "offline-fallback");

        await Task.CompletedTask;
    }
}

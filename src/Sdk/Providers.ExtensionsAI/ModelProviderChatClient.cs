using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.AI;
using MinGo.Agents.Core;

namespace MinGo.Agents.Providers.ExtensionsAI;

/// <summary>Stateless IChatClient adapter over a MinGo <see cref="IModelProvider"/>. Messages, system instructions,
/// tool declarations, output budget and reasoning effort map into <see cref="ModelRequest"/>; text, function calls,
/// usage, response model/ID and finish reason map back to Microsoft.Extensions.AI responses. The adapter never executes
/// tools: tool declarations are forwarded and calls are returned to the caller. MinGo keeps execution ownership when
/// the host passes declaration-only tools (<see cref="AgentToolExtensions.ToAIFunctionDeclaration"/>) or disables any
/// FunctionInvokingChatClient layer. Conversation/continuation identifiers, private reasoning content and thought
/// signatures are never replayed; sampling and response-format options not represented by ModelRequest are ignored.
/// The wrapped provider lifetime is owned by the host and is not disposed by this adapter.
/// The adapter is fixed-model and has no routing capability: when constructed with a modelId, an explicit
/// <see cref="ChatOptions.ModelId"/> for a different model throws <see cref="NotSupportedException"/> before the
/// provider is invoked. When unbound, a requested <see cref="ChatOptions.ModelId"/> is never reported as the actual
/// response model. Responses and final stream updates use the provider-reported response model when present and
/// fall back to the bound constructor model; live deltas can only use that bound fallback.</summary>
public sealed class ModelProviderChatClient : IChatClient
{
    private readonly IModelProvider provider;
    private readonly ChatClientMetadata metadata;
    private readonly string? defaultModelId;

    public ChatClientMetadata Metadata => metadata;

    public ModelProviderChatClient(IModelProvider provider, string? modelId = null, string? providerName = null)
    {
        this.provider = provider ?? throw new ArgumentNullException(nameof(provider));
        if (modelId is not null) ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        if (providerName is not null) ArgumentException.ThrowIfNullOrWhiteSpace(providerName);
        defaultModelId = modelId;
        metadata = new(providerName ?? "MinGo.Agents", null, modelId);
    }

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        cancellationToken.ThrowIfCancellationRequested();
        var request = BuildRequest(messages, options);
        var response = await provider.CompleteAsync(request, null, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The model provider returned no response.");
        return ToResponse(response);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        cancellationToken.ThrowIfCancellationRequested();
        var request = BuildRequest(messages, options);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = linked.Token;
        var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true, SingleWriter = true
        });
        Task<AgentMessage> completion;
        try
        {
            completion = provider.CompleteAsync(request, delta =>
            {
                if (!string.IsNullOrEmpty(delta)) channel.Writer.TryWrite(delta);
                return ValueTask.CompletedTask;
            }, token);
        }
        catch
        {
            channel.Writer.TryComplete();
            throw;
        }
        async Task<(AgentMessage? Response, Exception? Error)> ObserveAsync()
        {
            try { return (await completion.ConfigureAwait(false), null); }
            catch (Exception error) { return (null, error); }
            finally { channel.Writer.TryComplete(); }
        }
        var observed = ObserveAsync();
        var streamed = false;
        try
        {
            while (await channel.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                while (channel.Reader.TryRead(out var delta))
                {
                    streamed = true;
                    yield return new ChatResponseUpdate(ChatRole.Assistant, delta) { ModelId = defaultModelId };
                }
            var (response, error) = await observed.ConfigureAwait(false);
            if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
            var message = response ?? throw new InvalidOperationException("The model provider returned no response.");
            var modelId = EffectiveModelId(message);
            var responseId = message.ModelResponse?.UpstreamId;
            if (!streamed && message.Text.Length > 0)
                yield return new ChatResponseUpdate(ChatRole.Assistant, message.Text) { ModelId = modelId, ResponseId = responseId };
            foreach (var call in message.ToolCalls)
                yield return new ChatResponseUpdate(ChatRole.Assistant, [ToFunctionCallContent(call)]) { ModelId = modelId, ResponseId = responseId };
            var usage = ToUsageDetails(message.ModelResponse?.Usage);
            yield return new ChatResponseUpdate(ChatRole.Assistant, usage is null ? [] : [new UsageContent(usage)])
            {
                ModelId = modelId, ResponseId = responseId, FinishReason = ToFinishReason(message)
            };
        }
        finally
        {
            linked.Cancel();
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceKey is not null) return null;
        if (serviceType == typeof(ChatClientMetadata)) return metadata;
        return serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose() { }

    void ValidateModelSelection(ChatOptions? options)
    {
        if (defaultModelId is null || string.IsNullOrWhiteSpace(options?.ModelId)) return;
        if (!string.Equals(options!.ModelId, defaultModelId, StringComparison.Ordinal))
            throw new NotSupportedException(
                $"This ModelProviderChatClient is bound to '{defaultModelId}' and does not support routing to '{options.ModelId}'.");
    }

    private ModelRequest BuildRequest(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        ValidateModelSelection(options);
        var system = new List<string>();
        if (!string.IsNullOrEmpty(options?.Instructions)) system.Add(options.Instructions);
        var mapped = new List<AgentMessage>();
        var calls = new Dictionary<string, ToolCall>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            ArgumentNullException.ThrowIfNull(message);
            var role = message.Role;
            if (role == ChatRole.System)
            {
                var systemText = ExtractSystemText(message);
                if (systemText.Length > 0) system.Add(systemText);
                continue;
            }
            var text = new StringBuilder();
            var functionCalls = new List<ToolCall>();
            var functionResults = new List<FunctionResultContent>();
            var attachments = new List<AgentAttachment>();
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case null:
                        throw new ArgumentException("Message content cannot be null.", nameof(messages));
                    case TextContent textContent:
                        text.Append(textContent.Text);
                        break;
                    case TextReasoningContent:
                        // Private reasoning is provider-owned and is not replayed through the bridge.
                        break;
                    case FunctionCallContent call:
                        if (call.InformationalOnly) break;
                        if (string.IsNullOrWhiteSpace(call.CallId) || string.IsNullOrWhiteSpace(call.Name) || call.Exception is not null)
                            throw new ArgumentException("A function call must have an ID, a name and no error.", nameof(messages));
                        var toolCall = new ToolCall(call.CallId, call.Name,
                            JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>()));
                        functionCalls.Add(toolCall);
                        calls[call.CallId] = toolCall;
                        break;
                    case FunctionResultContent result:
                        functionResults.Add(result);
                        break;
                    case DataContent data:
                        if (data.Data.IsEmpty)
                            throw new NotSupportedException("Uri-only DataContent is not supported by the MinGo bridge.");
                        if (string.IsNullOrWhiteSpace(data.MediaType))
                            throw new ArgumentException("Attachment media type is required.", nameof(messages));
                        var name = string.IsNullOrWhiteSpace(data.Name) ? "attachment" : data.Name;
                        attachments.Add(new AgentAttachment(name, data.MediaType, Convert.ToBase64String(data.Data.Span)));
                        break;
                    case UsageContent:
                        break;
                    default:
                        throw new NotSupportedException($"Unsupported message content '{content.GetType().Name}'.");
                }
            }
            if (role == ChatRole.Tool && functionResults.Count == 0)
                throw new ArgumentException("A tool message must contain a function result.", nameof(messages));
            if (functionResults.Count > 0)
            {
                if (role != ChatRole.Tool)
                    throw new ArgumentException("Function results must be carried by a tool message.", nameof(messages));
                foreach (var result in functionResults)
                {
                    if (string.IsNullOrWhiteSpace(result.CallId))
                        throw new ArgumentException("A function result must identify its call.", nameof(messages));
                    var call = calls.TryGetValue(result.CallId, out var known) ? known : new ToolCall(result.CallId, "", "{}");
                    mapped.Add(new AgentMessage("tool", ToResultText(result.Result), call) { ToolError = result.Exception is not null });
                }
                continue;
            }
            var roleName = role == ChatRole.Assistant ? "assistant" : role == ChatRole.User ? "user" : role.Value;
            if (string.IsNullOrWhiteSpace(roleName))
                throw new ArgumentException("Message role is required.", nameof(messages));
            mapped.Add(new AgentMessage(roleName, text.ToString())
            {
                Attachments = attachments,
                Calls = functionCalls.Count > 0 ? functionCalls : null
            });
        }
        return new ModelRequest(Guid.NewGuid(), system.Count > 0 ? string.Join("\n\n", system) : null, mapped,
            ConvertTools(options))
        {
            MaxOutputTokens = options?.MaxOutputTokens,
            ReasoningEffort = ToReasoningEffort(options?.Reasoning?.Effort)
        };
    }

    private static string ExtractSystemText(ChatMessage message)
    {
        var text = new StringBuilder();
        foreach (var content in message.Contents)
            switch (content)
            {
                case null:
                    throw new ArgumentException("Message content cannot be null.");
                case TextContent textContent:
                    text.Append(textContent.Text);
                    break;
                case TextReasoningContent:
                case UsageContent:
                    break;
                default:
                    throw new NotSupportedException($"Unsupported system message content '{content.GetType().Name}'.");
            }
        return text.ToString();
    }

    private static IReadOnlyList<AgentToolDefinition> ConvertTools(ChatOptions? options)
    {
        var source = options?.Tools;
        if (source is null || source.Count == 0 || options?.ToolMode is { } mode && mode.Equals(ChatToolMode.None))
            return [];
        var result = new List<AgentToolDefinition>(source.Count);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in source)
        {
            if (tool is null) throw new ArgumentException("Tool entries cannot be null.", nameof(options));
            if (tool is not AIFunctionDeclaration declaration)
                throw new NotSupportedException($"Only AIFunctionDeclaration tools are supported; '{tool.Name}' is {tool.GetType().Name}.");
            if (string.IsNullOrWhiteSpace(declaration.Name))
                throw new ArgumentException("A tool name is required.", nameof(options));
            if (!names.Add(declaration.Name))
                throw new ArgumentException($"Duplicate tool name '{declaration.Name}'.", nameof(options));
            var schema = declaration.JsonSchema;
            result.Add(new AgentToolDefinition(declaration.Name, declaration.Description ?? "",
                schema.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                    ? JsonSerializer.SerializeToElement(new { type = "object" }) : schema.Clone()));
        }
        return result;
    }

    private ChatResponse ToResponse(AgentMessage message)
    {
        var contents = new List<AIContent>();
        if (message.Text.Length > 0) contents.Add(new TextContent(message.Text));
        foreach (var call in message.ToolCalls) contents.Add(ToFunctionCallContent(call));
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            ModelId = EffectiveModelId(message),
            ResponseId = message.ModelResponse?.UpstreamId,
            FinishReason = ToFinishReason(message),
            Usage = ToUsageDetails(message.ModelResponse?.Usage)
        };
    }

    private string? EffectiveModelId(AgentMessage message) =>
        !string.IsNullOrWhiteSpace(message.ModelResponse?.ResponseModel) ? message.ModelResponse!.ResponseModel : defaultModelId;

    private static FunctionCallContent ToFunctionCallContent(ToolCall call)
    {
        if (string.IsNullOrWhiteSpace(call.Id) || string.IsNullOrWhiteSpace(call.Name))
            throw new InvalidOperationException("The model provider returned an invalid tool call.");
        Dictionary<string, object?>? arguments;
        try
        {
            arguments = string.IsNullOrWhiteSpace(call.Arguments)
                ? [] : JsonSerializer.Deserialize<Dictionary<string, object?>>(call.Arguments);
        }
        catch (JsonException error)
        {
            throw new JsonException("The model provider returned invalid tool arguments.", error);
        }
        return new FunctionCallContent(call.Id, call.Name,
            arguments ?? throw new JsonException("The model provider returned non-object tool arguments."));
    }

    private static string ToResultText(object? result) => result switch
    {
        null => "",
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? "",
        JsonElement element => element.GetRawText(),
        _ => JsonSerializer.Serialize(result)
    };

    private static UsageDetails? ToUsageDetails(ModelUsage? usage) => usage is null ? null : new UsageDetails
    {
        InputTokenCount = usage.Input,
        OutputTokenCount = usage.Output,
        CachedInputTokenCount = usage.CacheRead,
        ReasoningTokenCount = usage.Reasoning
    };

    private static ChatFinishReason ToFinishReason(AgentMessage message)
    {
        var reported = message.ModelResponse?.FinishReason;
        if (!string.IsNullOrWhiteSpace(reported))
            return reported.Trim().ToLowerInvariant() switch
            {
                "stop" or "end_turn" or "completed" => ChatFinishReason.Stop,
                "length" or "max_tokens" => ChatFinishReason.Length,
                "tool_calls" or "function_call" or "tool_use" => ChatFinishReason.ToolCalls,
                "content_filter" => ChatFinishReason.ContentFilter,
                var other => new ChatFinishReason(other)
            };
        return message.ToolCalls.Count > 0 ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop;
    }

    private static string? ToReasoningEffort(ReasoningEffort? effort) => effort switch
    {
        null => null,
        ReasoningEffort.None => "none",
        ReasoningEffort.Low => "low",
        ReasoningEffort.Medium => "medium",
        ReasoningEffort.High => "high",
        ReasoningEffort.ExtraHigh => "xhigh",
        _ => effort.Value.ToString().ToLowerInvariant()
    };
}

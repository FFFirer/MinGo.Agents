using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using MinGo.Agents.Core;

namespace MinGo.Agents.Providers.ExtensionsAI;

/// <summary>Stateless IChatClient bridge; Core retains all tool execution and recovery.</summary>
public sealed class ChatClientModelProvider : IModelProvider, IDisposable
{
    private readonly IChatClient client;
    private readonly string model;
    private readonly bool ownsClient;
    private int disposed;
    public ModelContextLimits? ContextLimits { get; }
    public IReadOnlyList<string> InputModalities { get; }
    /// <summary>The borrowed client's reasoning modes own effort and private signatures are not replayed; unsupported fields degrade.</summary>
    public ModelProviderCapabilities Capabilities { get; } = new()
    {
        SupportsReasoningEffort = false, SupportsThoughtSignatureReplay = false
    };
    public ChatClientModelProvider(IChatClient client, string model, ModelContextLimits? contextLimits = null,
        IReadOnlyList<string>? inputModalities = null, bool ownsClient = false)
    {
        ArgumentNullException.ThrowIfNull(client); ArgumentException.ThrowIfNullOrWhiteSpace(model);
        this.client = client; this.model = model; this.ownsClient = ownsClient; ContextLimits = contextLimits;
        InputModalities = Array.AsReadOnly((inputModalities ?? ["text"]).ToArray());
    }
    public async Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        request = Capabilities.Adapt(request);
        var messages = new List<ChatMessage>();
        if (request.SystemPrompt is { } system) messages.Add(new(ChatRole.System, system));
        foreach (var message in request.Messages)
        {
            AgentAttachment.Validate(message.Attachments, InputModalities);
            var calls = message.Calls ?? (message.Call is { } singleCall ? [singleCall] : []);
            var contents = new List<AIContent>();
            if (message.Role == "tool")
            {
                var result = message.Call ?? calls.FirstOrDefault() ?? throw new ArgumentException("A tool result must identify its call.");
                contents.Add(new FunctionResultContent(result.Id, message.Text)
                    { Exception = message.ToolError ? new InvalidOperationException("Tool execution failed.") : null });
            }
            else
            {
                contents.Add(new TextContent(message.Text));
                foreach (var call in calls)
                {
                    var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(call.Arguments) ?? throw new JsonException("Expected function arguments.");
                    contents.Add(new FunctionCallContent(call.Id, call.Name, arguments));
                }
                foreach (var attachment in message.Attachments)
                    contents.Add(new DataContent(Convert.FromBase64String(attachment.Data), attachment.MediaType) { Name = attachment.Name });
            }
            messages.Add(new(new ChatRole(message.Role), contents));
        }
        var options = new ChatOptions { ModelId = model, MaxOutputTokens = request.MaxOutputTokens,
            Tools = request.Tools.Select(tool => (AITool)new Declaration(tool)).ToList() };
        var text = new StringBuilder(); var resultCalls = new Dictionary<string, ToolCall>(StringComparer.Ordinal);
        ModelUsage? usage = null; string? responseModel = null, responseId = null, finish = null; double? firstOutput = null;
        var started = Stopwatch.GetTimestamp();
        var observation = new ModelResponseObservation(request.ObserveResponse);
        await foreach (var update in client.GetStreamingResponseAsync(messages, options, cancellationToken).WithCancellation(cancellationToken))
        {
            // Conversation/continuation IDs and raw representations deliberately remain private.
            var metadataBearing = update.ModelId is not null || update.ResponseId is not null || update.FinishReason is not null ||
                update.Contents.Any(content => content is UsageContent);
            responseModel = update.ModelId ?? responseModel; responseId = update.ResponseId ?? responseId;
            finish = update.FinishReason?.ToString() ?? finish;
            foreach (var content in update.Contents)
            {
                switch (content)
                {
                    case TextContent delta:
                        if (delta.Text.Length == 0) break;
                        firstOutput ??= Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        text.Append(delta.Text); if (onDelta is not null) await onDelta(delta.Text); break;
                    case FunctionCallContent function:
                        if (string.IsNullOrWhiteSpace(function.CallId) || string.IsNullOrWhiteSpace(function.Name) || function.Exception is not null)
                            throw new InvalidOperationException("Invalid function call from IChatClient.");
                        firstOutput ??= Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        var call = new ToolCall(function.CallId, function.Name, JsonSerializer.Serialize(function.Arguments ?? new Dictionary<string, object?>()));
                        if (resultCalls.TryGetValue(call.Id, out var previous) && previous != call)
                            throw new InvalidOperationException("Conflicting function call updates.");
                        resultCalls[call.Id] = call; break;
                    case UsageContent counts:
                        static long? Add(long? a, long? b) => a is null ? b : b is null ? a : checked(a.Value + b.Value);
                        usage = new(Add(usage?.Input, counts.Details.InputTokenCount), Add(usage?.Output, counts.Details.OutputTokenCount),
                            Add(usage?.CacheRead, counts.Details.CachedInputTokenCount), null, Add(usage?.Reasoning, counts.Details.ReasoningTokenCount));
                        break;
                    case TextReasoningContent: break;
                    default: throw new NotSupportedException("Unsupported response content from IChatClient.");
                }
            }
            await observation.DeliverAsync(new(usage, responseModel, responseId, finish, firstOutput), metadataBearing, cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new("assistant", text.ToString(), resultCalls.Values.FirstOrDefault()) { Calls = resultCalls.Count > 0 ? resultCalls.Values.ToArray() : null,
            ModelResponse = new(usage, responseModel, responseId, finish, firstOutput) };
    }
    public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0 && ownsClient) client.Dispose(); }
    private sealed class Declaration(AgentToolDefinition definition) : AIFunctionDeclaration
    {
        private readonly JsonElement schema = definition.Parameters.Clone();
        public override string Name => definition.Name;
        public override string Description => definition.Description;
        public override JsonElement JsonSchema => schema;
    }
}

using MinGo.Agents.Core;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace MinGo.Agents.Providers;

public sealed record ProtocolCall(string ProviderId, HttpClient Http, Uri Endpoint, Guid SessionId, string Model,
    IReadOnlyList<AgentMessage> History, IReadOnlyList<AgentToolDefinition> Tools, int? MaxOutputTokens,
    string ChatTokenParameter, string? SessionHeader, Func<HttpRequestMessage, CancellationToken, ValueTask> Authenticate,
    bool IncludeUsage)
{
    public string? ReasoningEffort { get; init; }
    public bool DeepSeekThinking { get; init; }
    public bool PreserveChatReasoning { get; init; }
    public Action<IDictionary<string, object>>? ConfigureChatReasoning { get; init; }
}

public interface IModelProtocol
{
    string Id { get; }
    string Revision => "1";
    void Validate(ProtocolCall call) { }
    IAsyncEnumerable<ModelUpdate> GenerateAsync(ProtocolCall call, CancellationToken ct);
}

internal sealed class ChatCompletionsProtocol : IModelProtocol
{
    public string Id => "chat";

    public IAsyncEnumerable<ModelUpdate> GenerateAsync(ProtocolCall call, CancellationToken ct) =>
        new OpenAiCompatibleProvider(call.Model, call.Http, call.Endpoint, null)
        {
            AuthenticateAsync = call.Authenticate,
            EnableTools = call.Tools.Count > 0,
            IncludeUsage = call.IncludeUsage,
            MaxOutputTokens = call.MaxOutputTokens,
            OutputTokenParameter = call.ChatTokenParameter,
            SessionHeader = call.SessionHeader,
            ConfigureReasoning = call.ConfigureChatReasoning,
            PreserveReasoning = call.PreserveChatReasoning
        }.StreamAsync(call.History, call.Tools, ct, call.ReasoningEffort);
}

internal abstract class SseModelProtocol : IModelProtocol
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public abstract string Id { get; }
    protected abstract object Encode(ProtocolCall call, string? instructions, IEnumerable<AgentMessage> conversation);
    protected abstract IAsyncEnumerable<ModelUpdate> DecodeAsync(IAsyncEnumerable<JsonElement> events, CancellationToken ct);

    protected virtual void Configure(HttpRequestMessage request) { }

    public async IAsyncEnumerable<ModelUpdate> GenerateAsync(ProtocolCall call, [EnumeratorCancellation] CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, call.Endpoint);
        await call.Authenticate(request, ct);
        if (call.SessionHeader is { } session) request.Headers.Add("x-opencode-session", session);
        Configure(request);
        var instructions = call.History.FirstOrDefault(message => message.Role == "system")?.Text;
        var conversation = call.History.Where(message => message.Role != "system");
        request.Content = JsonContent.Create(Encode(call, instructions, conversation), options: Json);
        using var response = await call.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        await foreach (var update in DecodeAsync(ReadEventsAsync(reader, ct), ct))
            yield return update;
    }

    private static async IAsyncEnumerable<JsonElement> ReadEventsAsync(StreamReader reader, [EnumeratorCancellation] CancellationToken ct)
    {
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]") yield break;
            if (data.Length == 0) continue;
            using var document = JsonDocument.Parse(data);
            var item = document.RootElement;
            if (item.TryGetProperty("error", out _))
                throw new InvalidOperationException("Provider returned an error.");
            yield return item;
        }
    }
    protected static IEnumerable<(string Role, object[] Content)> GroupMessages(
        IReadOnlyList<AgentMessage> history, Func<AgentMessage, IEnumerable<object>> content)
    {
        for (var index = 0; index < history.Count; index++)
        {
            var message = history[index];
            if (message.Role != "tool")
            {
                yield return (message.Role, content(message).ToArray());
                continue;
            }

            var results = new List<object>(content(message));
            while (index + 1 < history.Count && history[index + 1].Role == "tool")
                results.AddRange(content(history[++index]));
            yield return ("user", results.ToArray());
        }
    }

    protected static JsonElement Arguments(ToolCall call)
    {
        try
        {
            var value = JsonSerializer.Deserialize<JsonElement>(call.Arguments);
            if (value.ValueKind == JsonValueKind.Object) return value;
        }
        catch (JsonException) { }
        return JsonSerializer.SerializeToElement(new { });
    }

}

internal sealed class ResponsesProtocol : SseModelProtocol
{
    public override string Id => "responses";

    protected override object Encode(ProtocolCall call, string? instructions, IEnumerable<AgentMessage> conversation) =>
        new
        {
            model = call.Model, stream = true, store = false,
            reasoning = call.ReasoningEffort is { } effort ? new { effort } : null,
            max_output_tokens = call.MaxOutputTokens,
            instructions,
            input = conversation.SelectMany(ResponsesInput),
            tools = call.Tools.Count > 0 ? call.Tools.Select(tool => new { type = "function", name = tool.Name,
                description = tool.Description, parameters = tool.Parameters }) : null
        };

    protected override async IAsyncEnumerable<ModelUpdate> DecodeAsync(IAsyncEnumerable<JsonElement> events,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var calls = new List<ToolCall>();
        await foreach (var item in events.WithCancellation(ct))
        {
            switch (item.GetProperty("type").GetString())
            {
                case "response.output_text.delta":
                    yield return new ModelUpdate(item.GetProperty("delta").GetString());
                    break;
                case "response.output_item.done":
                    var output = item.GetProperty("item");
                    if (output.GetProperty("type").GetString() == "function_call")
                        calls.Add(new ToolCall(output.GetProperty("call_id").GetString()!,
                            output.GetProperty("name").GetString()!, output.GetProperty("arguments").GetString()!));
                    break;
                case "response.completed":
                    var completed = item.GetProperty("response");
                    yield return new ModelUpdate
                    {
                        Usage = UsageParser.OpenAi(UsageParser.Child(completed, "usage"), "input_tokens", "output_tokens"),
                        ResponseModel = UsageParser.String(completed, "model"),
                        UpstreamId = UsageParser.String(completed, "id"),
                        FinishReason = calls.Count > 0 ? "tool_calls" : "stop"
                    };
                    foreach (var call in calls) yield return new ModelUpdate(Tool: call);
                    yield break;
                case "response.incomplete":
                    var incomplete = item.GetProperty("response");
                    if (calls.Count == 0 &&
                        UsageParser.String(UsageParser.Child(incomplete, "incomplete_details"), "reason") == "max_output_tokens")
                    {
                        yield return new ModelUpdate
                        {
                            Usage = UsageParser.OpenAi(UsageParser.Child(incomplete, "usage"), "input_tokens", "output_tokens"),
                            ResponseModel = UsageParser.String(incomplete, "model"),
                            UpstreamId = UsageParser.String(incomplete, "id"),
                            FinishReason = "length"
                        };
                        yield break;
                    }
                    throw new InvalidOperationException("Provider did not finish its response.");
                case "error":
                case "response.failed":
                    throw new InvalidOperationException("Provider did not finish its response.");
            }
        }
        throw new InvalidOperationException("Provider did not finish its response.");
    }

    private static IEnumerable<object> ResponsesInput(AgentMessage message)
    {
        if (message.Role == "tool")
        {
            yield return new { type = "function_call_output", call_id = message.Call!.Id, output = message.Text };
            yield break;
        }
        if (message.Role == "user" && message.Attachments.Count > 0)
            yield return new { role = "user", content = AttachmentWire.Encode(message, "responses") };
        else if (message.Text.Length > 0)
            yield return new { role = message.Role, content = message.Text };
        foreach (var call in message.ToolCalls)
            yield return new { type = "function_call", call_id = call.Id, name = call.Name, arguments = call.Arguments };
    }
}

internal sealed class MessagesProtocol : SseModelProtocol
{
    public override string Id => "messages";
    protected override void Configure(HttpRequestMessage request) => request.Headers.Add("anthropic-version", "2023-06-01");
    protected override object Encode(ProtocolCall call, string? instructions, IEnumerable<AgentMessage> conversation) =>
        new
        {
            model = call.Model, stream = true, max_tokens = call.MaxOutputTokens ?? 4096,
            thinking = call.ReasoningEffort is { } effort && (call.DeepSeekThinking || effort == "none")
                ? new { type = effort == "none" ? "disabled" : "enabled" } : null,
            output_config = call.ReasoningEffort is { } level && level != "none" ? new { effort = level } : null,
            system = instructions,
            messages = GroupMessages(conversation.ToArray(), AnthropicContent).Select(m => new { role = m.Role, content = m.Content }),
            tools = call.Tools.Count > 0 ? call.Tools.Select(tool => new { name = tool.Name, description = tool.Description, input_schema = tool.Parameters }) : null
        };

    protected override async IAsyncEnumerable<ModelUpdate> DecodeAsync(IAsyncEnumerable<JsonElement> events,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var pending = new SortedDictionary<int, (string Id, string Name, JsonElement Input, StringBuilder Arguments)>();
        string? finish = null;
        await foreach (var item in events.WithCancellation(ct))
        {
            switch (item.GetProperty("type").GetString())
            {
                case "message_start":
                    var message = item.GetProperty("message");
                    yield return new ModelUpdate
                    {
                        Usage = UsageParser.Anthropic(UsageParser.Child(message, "usage")) with { Output = null },
                        ResponseModel = UsageParser.String(message, "model"),
                        UpstreamId = UsageParser.String(message, "id")
                    };
                    break;
                case "content_block_start":
                    var block = item.GetProperty("content_block");
                    if (block.GetProperty("type").GetString() == "tool_use")
                    {
                        pending.Add(item.GetProperty("index").GetInt32(),
                            (block.GetProperty("id").GetString()!, block.GetProperty("name").GetString()!,
                            block.GetProperty("input").Clone(), new StringBuilder()));
                    }
                    break;
                case "content_block_delta":
                    var change = item.GetProperty("delta");
                    if (change.TryGetProperty("text", out var text)) yield return new ModelUpdate(text.GetString());
                    if (change.TryGetProperty("partial_json", out var json))
                        pending[item.GetProperty("index").GetInt32()].Arguments.Append(json.GetString());
                    break;
                case "message_delta":
                    yield return new ModelUpdate { Usage = UsageParser.Anthropic(UsageParser.Child(item, "usage")) };
                    finish = UsageParser.String(item.GetProperty("delta"), "stop_reason");
                    break;
                case "message_stop":
                    if (finish == "max_tokens" && pending.Count == 0)
                    {
                        yield return new ModelUpdate { FinishReason = "length" };
                        yield break;
                    }
                    if (finish is not ("end_turn" or "tool_use" or "stop_sequence") ||
                        (pending.Count > 0) != (finish == "tool_use"))
                        throw new InvalidOperationException("Provider did not finish its response.");
                    yield return new ModelUpdate { FinishReason = finish == "tool_use" ? "tool_calls" : "stop" };
                    foreach (var part in pending.Values)
                        yield return new ModelUpdate(Tool: new ToolCall(part.Id, part.Name,
                            part.Arguments.Length == 0 ? part.Input.GetRawText() : part.Arguments.ToString()));
                    yield break;
                case "error":
                    throw new InvalidOperationException("Provider did not finish its response.");
            }
        }
        throw new InvalidOperationException("Provider did not finish its response.");
    }

    private static IEnumerable<object> AnthropicContent(AgentMessage message)
    {
        if (message.Role == "tool")
        {
            yield return new { type = "tool_result", tool_use_id = message.Call!.Id, content = message.Text,
                is_error = message.ToolError };
            yield break;
        }

        foreach (var part in AttachmentWire.Encode(message, "messages")) yield return part;
        foreach (var call in message.ToolCalls)
            yield return new { type = "tool_use", id = call.Id, name = call.Name, input = Arguments(call) };
    }
}

internal sealed class GenerateContentProtocol : SseModelProtocol
{
    public override string Id => "generate-content";

    protected override object Encode(ProtocolCall call, string? instructions, IEnumerable<AgentMessage> conversation) =>
        new
        {
            generationConfig = call.MaxOutputTokens is not null || call.ReasoningEffort is not null
                ? new { maxOutputTokens = call.MaxOutputTokens, thinkingConfig = call.ReasoningEffort is { } level
                    ? new { thinkingLevel = level.ToUpperInvariant() } : null } : null,
            systemInstruction = instructions is null ? null : new { parts = new[] { new { text = instructions } } },
            contents = GroupMessages(conversation.ToArray(), GoogleParts).Select(m => new { role = m.Role == "assistant" ? "model" : "user", parts = m.Content }),
            tools = call.Tools.Count > 0 ? new[] { new { functionDeclarations = call.Tools } } : null
        };

    protected override async IAsyncEnumerable<ModelUpdate> DecodeAsync(IAsyncEnumerable<JsonElement> events,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var calls = new List<ToolCall>();
        string? finish = null;
        await foreach (var item in events.WithCancellation(ct))
        {
            var usage = UsageParser.Child(item, "usageMetadata");
            if (usage.ValueKind == JsonValueKind.Object)
                yield return new ModelUpdate
                {
                    Usage = new ModelUsage(UsageParser.Read(usage, "promptTokenCount"),
                        UsageParser.Read(usage, "candidatesTokenCount") + (UsageParser.Read(usage, "thoughtsTokenCount") ?? 0),
                        UsageParser.Read(usage, "cachedContentTokenCount"), Reasoning: UsageParser.Read(usage, "thoughtsTokenCount")),
                    ResponseModel = UsageParser.String(item, "modelVersion"),
                    UpstreamId = UsageParser.String(item, "responseId")
                };
            if (!item.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
                continue;
            var candidate = candidates[0];
            if (candidate.TryGetProperty("finishReason", out var reason))
                finish = reason.GetString();
            if (!candidate.TryGetProperty("content", out var content)) continue;
            foreach (var part in content.GetProperty("parts").EnumerateArray())
            {
                if (part.TryGetProperty("thought", out var thought) && thought.GetBoolean()) continue;
                if (part.TryGetProperty("text", out var delta)) yield return new ModelUpdate(delta.GetString());
                if (part.TryGetProperty("functionCall", out var function))
                    calls.Add(new ToolCall(Guid.NewGuid().ToString("N"),
                        function.GetProperty("name").GetString()!,
                        function.TryGetProperty("args", out var args) ? args.GetRawText() : "{}")
                    {
                            ThoughtSignature = part.TryGetProperty("thoughtSignature", out var signature) ? signature.GetString() : null
                    });
            }

        }
        if (finish == "MAX_TOKENS" && calls.Count == 0)
        {
            yield return new ModelUpdate { FinishReason = "length" };
            yield break;
        }
        if (finish != "STOP") throw new InvalidOperationException("Provider did not finish its response.");
        yield return new ModelUpdate { FinishReason = calls.Count > 0 ? "tool_calls" : "stop" };
        foreach (var call in calls) yield return new ModelUpdate(Tool: call);
    }

    private static IEnumerable<object> GoogleParts(AgentMessage message)
    {
        if (message.Role == "tool")
        {
            yield return new { functionResponse = new { name = message.Call!.Name, response = new { result = message.Text } } };
            yield break;
        }

        foreach (var part in AttachmentWire.Encode(message, "generate-content")) yield return part;
        foreach (var call in message.ToolCalls)
        {
            var functionCall = new { name = call.Name, args = Arguments(call) };
            yield return call.ThoughtSignature is { } signature
                ? new { functionCall, thoughtSignature = signature }
                : (object)new { functionCall };
        }
    }
}

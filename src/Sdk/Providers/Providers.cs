using MinGo.Agents.Core;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace MinGo.Agents.Providers;

public sealed class OpenAiCompatibleProvider(string model, HttpClient http, Uri endpoint, string? apiKey)
    : IModelProvider
{
    public Func<string?>? GetApiKey { private get; init; }
    internal Func<HttpRequestMessage, CancellationToken, ValueTask>? AuthenticateAsync { get; init; }
    public bool IncludeUsage { private get; init; }
    public bool EnableTools { private get; init; } = true;
    public int? MaxOutputTokens { private get; init; }
    public string? SessionHeader { private get; init; }
    public string OutputTokenParameter { private get; init; } = "max_tokens";
    internal Action<IDictionary<string, object>>? ConfigureReasoning { get; init; }
    internal bool PreserveReasoning { get; init; }

    public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta,
        CancellationToken cancellationToken) =>
        ModelCompletion.CollectAsync(StreamAsync(ModelCompletion.WithSystemPrompt(request), request.Tools, cancellationToken,
                request.ReasoningEffort, request.MaxOutputTokens),
            onDelta, cancellationToken, request.ObserveResponse);

    internal async IAsyncEnumerable<ModelUpdate> StreamAsync(IReadOnlyList<AgentMessage> history, IReadOnlyList<AgentToolDefinition> tools,
        [EnumeratorCancellation] CancellationToken cancellationToken, string? reasoningEffort = null, int? outputTokens = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (AuthenticateAsync is { } authenticate) await authenticate(request, cancellationToken);
        else ConnectionAuthentication.ApplyBearer(request, GetApiKey is { } getKey ? getKey() : apiKey);

        if (SessionHeader is not null) request.Headers.Add("x-opencode-session", SessionHeader);
        var body = new Dictionary<string, object>
        {
            ["model"] = model,
            ["stream"] = true,
            ["messages"] = history.Select(ToWireMessage)
        };
        if (IncludeUsage) body["stream_options"] = new { include_usage = true };
        if (reasoningEffort is not null) body["reasoning_effort"] = reasoningEffort;
        ConfigureReasoning?.Invoke(body);
        if ((outputTokens ?? MaxOutputTokens) is { } limit) body[OutputTokenParameter] = limit;
        if (EnableTools && tools.Count > 0)
        {
            body["tools"] = tools.Select(tool => new { type = "function", function = tool });
        }
        request.Content = JsonContent.Create(body);

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken));
        var pending = new SortedDictionary<int, (string? Id, StringBuilder Name, StringBuilder Arguments)>();
        var reasoning = new StringBuilder();
        var hasReasoning = false;
        string? finish = null;

        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]") break;
            using var document = JsonDocument.Parse(data);
            var item = document.RootElement;
            var usage = UsageParser.Child(item, "usage");
            yield return new ModelUpdate
            {
                Usage = usage.ValueKind == JsonValueKind.Object
                    ? UsageParser.OpenAi(usage, "prompt_tokens", "completion_tokens") : null,
                ResponseModel = UsageParser.String(item, "model"),
                UpstreamId = UsageParser.String(item, "id")
            };
            if (!item.TryGetProperty("choices", out var choices))
                throw new InvalidOperationException("Unexpected model stream response.");
            if (choices.GetArrayLength() == 0) continue;

            var choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                finish = reason.GetString();
            if (!choice.TryGetProperty("delta", out var delta)) continue;
            if (PreserveReasoning && delta.TryGetProperty("reasoning_content", out var thought) && thought.ValueKind == JsonValueKind.String)
            { hasReasoning = true; reasoning.Append(thought.GetString()); }
            if (delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                yield return new ModelUpdate(content.GetString());
            if (!delta.TryGetProperty("tool_calls", out var calls) || calls.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var call in calls.EnumerateArray())
            {
                var index = call.GetProperty("index").GetInt32();
                if (!pending.TryGetValue(index, out var parts))
                    parts = (null, new StringBuilder(), new StringBuilder());
                if (call.TryGetProperty("id", out var callId)) parts.Id = callId.GetString();
                if (call.TryGetProperty("function", out var function))
                {
                    if (function.TryGetProperty("name", out var name)) parts.Name.Append(name.GetString());
                    if (function.TryGetProperty("arguments", out var args)) parts.Arguments.Append(args.GetString());
                }
                pending[index] = parts;
            }
        }

        if (finish == "tool_calls" && pending.Count > 0 && pending.Values.All(call => call.Id is not null))
        {
            foreach (var call in pending.Values)
                yield return new ModelUpdate(Tool: new ToolCall(call.Id!, call.Name.ToString(), call.Arguments.ToString())
                    { ThoughtSignature = hasReasoning ? reasoning.ToString() : null });
        }
        else if (finish is not ("stop" or "length") || pending.Count > 0)
            throw new InvalidOperationException("The model did not finish its response.");
        yield return new ModelUpdate { FinishReason = finish };
    }

    private object ToWireMessage(AgentMessage message)
    {
        if (message.Role == "user" && message.Attachments.Count > 0)
            return new { role = "user", content = AttachmentWire.Encode(message, "chat") };
        if (message.Role == "tool")
            return new { role = "tool", content = message.Text, tool_call_id = message.Call!.Id };

        if (message.ToolCalls.Count > 0)
        {
            if (PreserveReasoning && message.ToolCalls.FirstOrDefault()?.ThoughtSignature is { } reasoning)
                return new { role = "assistant", content = message.Text, reasoning_content = reasoning,
                    tool_calls = message.ToolCalls.Select(call => new { id = call.Id, type = "function", function = new { name = call.Name, arguments = call.Arguments } }) };
            return new
            {
                role = "assistant",
                content = message.Text,
                tool_calls = message.ToolCalls.Select(call => new { id = call.Id, type = "function",
                    function = new { name = call.Name, arguments = call.Arguments } })
            };
        }

        return new { role = message.Role, content = message.Text };
    }
}

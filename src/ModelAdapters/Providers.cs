using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace MinGo.Agents.Core;

public sealed class OpenAiCompatibleProvider(string id, HttpClient http, Uri endpoint, string? apiKey)
    : IModelProvider
{
    public string Id => id;

    public Func<string?>? GetApiKey { private get; init; }
    public bool IncludeUsage { private get; init; }
    public bool EnableTools { private get; init; } = true;
    public int? MaxOutputTokens { private get; init; }
    public string? SessionHeader { private get; init; }
    public string OutputTokenParameter { private get; init; } = "max_tokens";

    public IAsyncEnumerable<ModelUpdate> GenerateAsync(string model, IReadOnlyList<AgentMessage> history,
        CancellationToken cancellationToken) =>
        GenerateAsync(Guid.Empty, model, history, [AgentTool.UtcTime.Definition], cancellationToken);

    public async IAsyncEnumerable<ModelUpdate> GenerateAsync(Guid sessionId, string model,
        IReadOnlyList<AgentMessage> history, IReadOnlyList<AgentToolDefinition> tools,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        var key = GetApiKey is { } getKey ? getKey() : apiKey;
        if (!string.IsNullOrWhiteSpace(key))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        if (SessionHeader is not null) request.Headers.Add("x-opencode-session", SessionHeader);
        var body = new Dictionary<string, object>
        {
            ["model"] = model,
            ["stream"] = true,
            ["messages"] = history.Select(ToWireMessage)
        };
        if (IncludeUsage) body["stream_options"] = new { include_usage = true };
        if (MaxOutputTokens is { } limit) body[OutputTokenParameter] = limit;
        if (EnableTools && tools.Count > 0)
        {
            body["tools"] = tools.Select(tool => new { type = "function", function = tool });
        }
        request.Content = JsonContent.Create(body);

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken));
        var pending = new SortedDictionary<int, (string? Id, StringBuilder Name, StringBuilder Arguments)>();
        string? finish = null;

        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]") break;
            using var document = JsonDocument.Parse(data);
            var item = document.RootElement;
            var usage = ProtocolUsage.Child(item, "usage");
            yield return new ModelUpdate
            {
                Usage = usage.ValueKind == JsonValueKind.Object
                    ? ProtocolUsage.OpenAi(usage, "prompt_tokens", "completion_tokens") : null,
                ResponseModel = ProtocolUsage.String(item, "model"),
                UpstreamId = ProtocolUsage.String(item, "id")
            };
            if (!item.TryGetProperty("choices", out var choices))
                throw new InvalidOperationException("Unexpected model stream response.");
            if (choices.GetArrayLength() == 0) continue;

            var choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                finish = reason.GetString();
            if (!choice.TryGetProperty("delta", out var delta)) continue;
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
                yield return new ModelUpdate(Tool: new ToolCall(call.Id!, call.Name.ToString(), call.Arguments.ToString()));
        }
        else if (finish != "stop" || pending.Count > 0)
            throw new InvalidOperationException("The model did not finish its response.");
    }

    private static object ToWireMessage(AgentMessage message)
    {
        if (message.Role == "tool")
            return new { role = "tool", content = message.Text, tool_call_id = message.Call!.Id };

        if (message.GetToolCalls().Count > 0)
            return new
            {
                role = "assistant",
                content = message.Text,
                tool_calls = message.GetToolCalls().Select(call => new { id = call.Id, type = "function",
                    function = new { name = call.Name, arguments = call.Arguments } })
            };

        return new { role = message.Role, content = message.Text };
    }
}

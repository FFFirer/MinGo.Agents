using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace MinGo.Agents.Core;

public sealed class DemoProvider : IModelProvider
{
    public string Id => "demo";

    public async IAsyncEnumerable<ModelUpdate> GenerateAsync(string model, IReadOnlyList<AgentMessage> history,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var last = history[^1];
        if (last.Role == "user" && last.Text.Trim().Equals("/time", StringComparison.OrdinalIgnoreCase))
        {
            yield return new ModelUpdate(Tool: new ToolCall("demo-time", "utc_time", "{}"));
            yield break;
        }

        var reply = last.Role == "tool"
            ? "当前 UTC 时间：" + last.Text
            : $"演示模型 · 第 {history.Count(m => m.Role == "user")} 轮\n\n你说：{last.Text}\n\n输入 /time 可以体验工具调用。";
        foreach (var part in reply.Chunk(8))
        {
            await Task.Delay(18, cancellationToken);
            yield return new ModelUpdate(new string(part));
        }
    }
}

public sealed class OpenAiCompatibleProvider(string id, HttpClient http, Uri endpoint, string? apiKey)
    : IModelProvider
{
    public string Id => id;

    public Func<string?>? GetApiKey { private get; init; }
    public bool EnableTools { private get; init; } = true;
    public int? MaxOutputTokens { private get; init; }
    public string? SessionHeader { private get; init; }
    public string OutputTokenParameter { private get; init; } = "max_tokens";

    public async IAsyncEnumerable<ModelUpdate> GenerateAsync(string model, IReadOnlyList<AgentMessage> history,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        var key = GetApiKey is { } getKey ? getKey() : apiKey;
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        if (SessionHeader is not null) request.Headers.Add("x-opencode-session", SessionHeader);
        var body = new Dictionary<string, object>
        {
            ["model"] = model,
            ["stream"] = true,
            ["messages"] = history.Select(ToWireMessage)
        };
        if (MaxOutputTokens is { } limit) body[OutputTokenParameter] = limit;
        if (EnableTools)
        {
            body["parallel_tool_calls"] = false;
            body["tools"] = new[] { new
            {
                type = "function",
                function = new { name = "utc_time", description = "Get the current UTC time.",
                    parameters = new { type = "object", properties = new Dictionary<string, object>() } }
            } };
        }
        request.Content = JsonContent.Create(body);

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken));
        string? toolId = null;
        var name = new StringBuilder();
        var arguments = new StringBuilder();
        string? finish = null;

        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]") break;
            using var document = JsonDocument.Parse(data);
            if (!document.RootElement.TryGetProperty("choices", out var choices))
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
                if (call.GetProperty("index").GetInt32() != 0)
                    throw new InvalidOperationException("The provider returned parallel tool calls.");
                if (call.TryGetProperty("id", out var callId)) toolId = callId.GetString();
                if (!call.TryGetProperty("function", out var function)) continue;
                if (function.TryGetProperty("name", out var part)) name.Append(part.GetString());
                if (function.TryGetProperty("arguments", out var args)) arguments.Append(args.GetString());
            }
        }

        if (finish == "tool_calls" && toolId is not null)
            yield return new ModelUpdate(Tool: new ToolCall(toolId, name.ToString(), arguments.ToString()));
        else if (finish != "stop")
            throw new InvalidOperationException("The model did not finish its response.");
    }

    private static object ToWireMessage(AgentMessage message)
    {
        if (message.Role == "tool")
            return new { role = "tool", content = message.Text, tool_call_id = message.Call!.Id };

        if (message.Call is { } call)
            return new
            {
                role = "assistant",
                content = message.Text,
                tool_calls = new[] { new { id = call.Id, type = "function",
                    function = new { name = call.Name, arguments = call.Arguments } } }
            };

        return new { role = message.Role, content = message.Text };
    }
}

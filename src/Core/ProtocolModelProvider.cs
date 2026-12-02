using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace MinGo.Agents.Core;

public sealed record ModelProtocol(string Id, bool Streaming = true, bool? Tools = null,
    string[]? InputModalities = null, string? SystemPromptUpdate = null, string? ToolUpdate = null);

public sealed record ModelRoute(string Protocol, ModelProtocol[]? Protocols = null);

public sealed class ProtocolModelProvider(string id, HttpClient http, IReadOnlyDictionary<string, ModelRoute> models,
    Func<string?> getApiKey, Func<string, string, Uri> endpoint, bool sendSession,
    bool enableTools, int? maxOutputTokens, string chatTokenParameter) : IModelProvider
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };
    private static readonly object Parameters = new { type = "object", properties = new Dictionary<string, object>() };
    private const string ToolName = "utc_time";
    private const string ToolDescription = "Get the current UTC time.";
    public string Id => id;

    public IAsyncEnumerable<ModelUpdate> GenerateAsync(string model, IReadOnlyList<AgentMessage> history,
        CancellationToken cancellationToken) => GenerateAsync(Guid.NewGuid(), model, history, cancellationToken);

    public async IAsyncEnumerable<ModelUpdate> GenerateAsync(Guid sessionId, string model,
        IReadOnlyList<AgentMessage> history, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var key = getApiKey();
        var route = models[model];
        var available = (route.Protocols ?? [new ModelProtocol(route.Protocol)]).Where(p => p.Streaming && (p.InputModalities is not { Length: > 0 } || p.InputModalities.Contains("text")));
        var preferred = available.OrderByDescending(p => p.Id == route.Protocol).ToArray();
        // An explicit lack of tool support makes that route unsuitable for tool-enabled turns.
        var selected = (enableTools ? preferred.FirstOrDefault(p => p.Tools != false) : null)
            ?? preferred.FirstOrDefault()
            ?? throw new InvalidOperationException("No protocol can stream text for this model.");
        var tools = enableTools && selected.Tools != false;
        var protocol = selected.Id;
        var uri = endpoint(protocol, model);
        var session = sendSession ? $"ses_{sessionId:N}" : null;
        if (protocol == "chat")
        {
            var chat = new OpenAiCompatibleProvider(id, http, uri, key)
            {
                EnableTools = tools,
                MaxOutputTokens = maxOutputTokens,
                OutputTokenParameter = chatTokenParameter,
                SessionHeader = session
            };
            await foreach (var update in chat.GenerateAsync(model, history, cancellationToken))
                yield return update;
            yield break;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        if (!string.IsNullOrWhiteSpace(key)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (session is not null) request.Headers.Add("x-opencode-session", session);
        if (protocol == "messages") request.Headers.Add("anthropic-version", "2023-06-01");

        request.Content = JsonContent.Create<object>(protocol switch
        {
            "responses" => new
            {
                model, stream = true, store = false, parallel_tool_calls = tools ? false : (bool?)null,
                max_output_tokens = maxOutputTokens,
                input = history.SelectMany(ResponsesInput),
                tools = tools ? new[] { new { type = "function", name = ToolName, description = ToolDescription,
                    parameters = new { type = "object", properties = new Dictionary<string, object>(),
                        additionalProperties = false }, strict = true } } : null
            },
            "messages" => new
            {
                model, stream = true, max_tokens = maxOutputTokens ?? 4096,
                messages = history.Select(m => new { role = m.Role == "tool" ? "user" : m.Role, content = AnthropicContent(m) }),
                tools = tools ? new[] { new { name = ToolName, description = ToolDescription, input_schema = Parameters } } : null
            },
            _ => new
            {
                generationConfig = maxOutputTokens is { } limit ? new { maxOutputTokens = limit } : null,
                contents = history.Select(m => new { role = m.Role == "assistant" ? "model" : "user", parts = GoogleParts(m) }),
                tools = tools ? new[] { new { functionDeclarations = new[] { new { name = ToolName,
                    description = ToolDescription, parameters = Parameters } } } } : null
            }
        }, options: Json);

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken));
        ToolCall? call = null;
        string? anthropicId = null;
        string? anthropicName = null;
        var anthropicArgs = new StringBuilder();
        var complete = false;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]") break;
            using var document = JsonDocument.Parse(data);
            var item = document.RootElement;
            if (item.TryGetProperty("error", out _))
                throw new InvalidOperationException("Provider returned an error.");

            if (protocol == "generate-content")
            {
                if (!item.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
                    continue;
                var candidate = candidates[0];
                if (candidate.TryGetProperty("finishReason", out var reason))
                    complete = reason.GetString() == "STOP";
                if (!candidate.TryGetProperty("content", out var content)) continue;
                foreach (var part in content.GetProperty("parts").EnumerateArray())
                {
                    if (part.TryGetProperty("thought", out var thought) && thought.GetBoolean()) continue;
                    if (part.TryGetProperty("text", out var delta)) yield return new ModelUpdate(delta.GetString());
                    if (part.TryGetProperty("functionCall", out var function))
                        call = SingleCall(call, new ToolCall(Guid.NewGuid().ToString("N"),
                            function.GetProperty("name").GetString()!,
                            function.TryGetProperty("args", out var args) ? args.GetRawText() : "{}")
                        {
                                ThoughtSignature = part.TryGetProperty("thoughtSignature", out var signature) ? signature.GetString() : null
                        });
                }
                continue;
            }

            switch (item.GetProperty("type").GetString())
            {
                case "response.output_text.delta":
                    yield return new ModelUpdate(item.GetProperty("delta").GetString());
                    break;
                case "response.output_item.done":
                    var output = item.GetProperty("item");
                    if (output.GetProperty("type").GetString() == "function_call")
                        call = SingleCall(call, new ToolCall(output.GetProperty("call_id").GetString()!,
                            output.GetProperty("name").GetString()!, output.GetProperty("arguments").GetString()!));
                    break;
                case "content_block_start":
                    var block = item.GetProperty("content_block");
                    if (block.GetProperty("type").GetString() == "tool_use")
                    {
                        if (anthropicId is not null)
                            throw new InvalidOperationException("Provider returned parallel tool calls.");
                        anthropicId = block.GetProperty("id").GetString();
                        anthropicName = block.GetProperty("name").GetString();
                    }
                    break;
                case "content_block_delta":
                    var change = item.GetProperty("delta");
                    if (change.TryGetProperty("text", out var text)) yield return new ModelUpdate(text.GetString());
                    if (change.TryGetProperty("partial_json", out var json)) anthropicArgs.Append(json.GetString());
                    break;
                case "message_delta":
                    complete = item.GetProperty("delta").GetProperty("stop_reason").GetString() is "end_turn" or "tool_use" or "stop_sequence";
                    break;
                case "message_stop":
                    if (!complete) throw new InvalidOperationException("Provider did not finish its response.");
                    if (anthropicId is not null)
                        call = new ToolCall(anthropicId, anthropicName!, anthropicArgs.Length == 0 ? "{}" : anthropicArgs.ToString());
                    if (call is not null) yield return new ModelUpdate(Tool: call);
                    yield break;
                case "response.completed":
                    if (call is not null) yield return new ModelUpdate(Tool: call);
                    yield break;
                case "error":
                case "response.failed":
                case "response.incomplete":
                    throw new InvalidOperationException("Provider did not finish its response.");
            }
        }

        if (protocol != "generate-content" || !complete)
            throw new InvalidOperationException("Provider did not finish its response.");
        if (call is not null) yield return new ModelUpdate(Tool: call);
    }

    private static ToolCall SingleCall(ToolCall? current, ToolCall next) => current is null
        ? next : throw new InvalidOperationException("Provider returned parallel tool calls.");

    private static IEnumerable<object> ResponsesInput(AgentMessage message)
    {
        if (message.Role == "tool")
        {
            yield return new { type = "function_call_output", call_id = message.Call!.Id, output = message.Text };
            yield break;
        }
        if (message.Text.Length > 0)
            yield return new { role = message.Role, content = message.Text };
        if (message.Call is { } call)
            yield return new { type = "function_call", call_id = call.Id, name = call.Name, arguments = call.Arguments };
    }

    private static object[] AnthropicContent(AgentMessage message)
    {
        if (message.Role == "tool")
            return [new { type = "tool_result", tool_use_id = message.Call!.Id, content = message.Text }];
        if (message.Call is not { } call)
            return [new { type = "text", text = message.Text }];
        var tool = new { type = "tool_use", id = call.Id, name = call.Name, input = JsonSerializer.Deserialize<JsonElement>(call.Arguments) };
        return message.Text.Length == 0 ? [tool] : [new { type = "text", text = message.Text }, tool];
    }

    private static object[] GoogleParts(AgentMessage message)
    {
        if (message.Role == "tool")
            return [new { functionResponse = new { name = message.Call!.Name, response = new { result = message.Text } } }];
        if (message.Call is not { } call)
            return [new { text = message.Text }];
        var functionCall = new { name = call.Name, args = JsonSerializer.Deserialize<JsonElement>(call.Arguments) };
        object tool = call.ThoughtSignature is { } signature
            ? new { functionCall, thoughtSignature = signature }
            : new { functionCall };
        return message.Text.Length == 0 ? [tool] : [new { text = message.Text }, tool];
    }
}

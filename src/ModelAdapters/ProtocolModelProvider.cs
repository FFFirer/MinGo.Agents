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
    public string Id => id;

    public IAsyncEnumerable<ModelUpdate> GenerateAsync(string model, IReadOnlyList<AgentMessage> history,
        CancellationToken cancellationToken) => GenerateAsync(Guid.NewGuid(), model, history, cancellationToken);

    public IAsyncEnumerable<ModelUpdate> GenerateAsync(Guid sessionId, string model,
        IReadOnlyList<AgentMessage> history, CancellationToken cancellationToken) =>
        GenerateAsync(sessionId, model, history, [AgentTool.UtcTime.Definition], cancellationToken);

    public async IAsyncEnumerable<ModelUpdate> GenerateAsync(Guid sessionId, string model,
        IReadOnlyList<AgentMessage> history, IReadOnlyList<AgentToolDefinition> definitions, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var key = getApiKey();
        var route = models[model];
        var available = (route.Protocols ?? [new ModelProtocol(route.Protocol)]).Where(p => p.Streaming && (p.InputModalities is not { Length: > 0 } || p.InputModalities.Contains("text")));
        var preferred = available.OrderByDescending(p => p.Id == route.Protocol).ToArray();
        // An explicit lack of tool support makes that route unsuitable for tool-enabled turns.
        var selected = (enableTools && definitions.Count > 0 ? preferred.FirstOrDefault(p => p.Tools != false) : null)
            ?? preferred.FirstOrDefault()
            ?? throw new InvalidOperationException("No protocol can stream text for this model.");
        var tools = enableTools && selected.Tools != false && definitions.Count > 0;
        var protocol = selected.Id;
        var uri = endpoint(protocol, model);
        var session = sendSession ? $"ses_{sessionId:N}" : null;
        if (protocol == "chat")
        {
            var chat = new OpenAiCompatibleProvider(id, http, uri, key)
            {
                EnableTools = tools,
                IncludeUsage = uri.Host is "api.openai.com" or "api.deepseek.com",
                MaxOutputTokens = maxOutputTokens,
                OutputTokenParameter = chatTokenParameter,
                SessionHeader = session
            };
            await foreach (var update in chat.GenerateAsync(sessionId, model, history, definitions, cancellationToken))
                yield return update;
            yield break;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        if (!string.IsNullOrWhiteSpace(key)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (session is not null) request.Headers.Add("x-opencode-session", session);
        if (protocol == "messages") request.Headers.Add("anthropic-version", "2023-06-01");

        var instructions = history.FirstOrDefault(message => message.Role == "system")?.Text;
        var conversation = history.Where(message => message.Role != "system");
        request.Content = JsonContent.Create<object>(protocol switch
        {
            "responses" => new
            {
                model, stream = true, store = false,
                max_output_tokens = maxOutputTokens,
                instructions,
                input = conversation.SelectMany(ResponsesInput),
                tools = tools ? definitions.Select(tool => new { type = "function", name = tool.Name,
                    description = tool.Description, parameters = tool.Parameters }) : null
            },
            "messages" => new
            {
                model, stream = true, max_tokens = maxOutputTokens ?? 4096,
                system = instructions,
                messages = GroupMessages(conversation.ToArray(), AnthropicContent).Select(m => new { role = m.Role, content = m.Content }),
                tools = tools ? definitions.Select(tool => new { name = tool.Name, description = tool.Description, input_schema = tool.Parameters }) : null
            },
            _ => new
            {
                generationConfig = maxOutputTokens is { } limit ? new { maxOutputTokens = limit } : null,
                systemInstruction = instructions is null ? null : new { parts = new[] { new { text = instructions } } },
                contents = GroupMessages(conversation.ToArray(), GoogleParts).Select(m => new { role = m.Role == "assistant" ? "model" : "user", parts = m.Content }),
                tools = tools ? new[] { new { functionDeclarations = definitions } } : null
            }
        }, options: Json);

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken));
        var calls = new List<ToolCall>();
        var pending = new SortedDictionary<int, (string Id, string Name, JsonElement Input, StringBuilder Arguments)>();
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
                var usage = ProtocolUsage.Child(item, "usageMetadata");
                if (usage.ValueKind == JsonValueKind.Object)
                    yield return new ModelUpdate
                    {
                        Usage = new ModelUsage(ProtocolUsage.Read(usage, "promptTokenCount"),
                            ProtocolUsage.Read(usage, "candidatesTokenCount") + (ProtocolUsage.Read(usage, "thoughtsTokenCount") ?? 0),
                            ProtocolUsage.Read(usage, "cachedContentTokenCount"), Reasoning: ProtocolUsage.Read(usage, "thoughtsTokenCount")),
                        ResponseModel = ProtocolUsage.String(item, "modelVersion"),
                        UpstreamId = ProtocolUsage.String(item, "responseId")
                    };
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
                        calls.Add(new ToolCall(Guid.NewGuid().ToString("N"),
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
                        calls.Add(new ToolCall(output.GetProperty("call_id").GetString()!,
                            output.GetProperty("name").GetString()!, output.GetProperty("arguments").GetString()!));
                    break;
                case "message_start":
                    var message = item.GetProperty("message");
                    yield return new ModelUpdate
                    {
                        Usage = ProtocolUsage.Anthropic(ProtocolUsage.Child(message, "usage")) with { Output = null },
                        ResponseModel = ProtocolUsage.String(message, "model"),
                        UpstreamId = ProtocolUsage.String(message, "id")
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
                    yield return new ModelUpdate { Usage = ProtocolUsage.Anthropic(ProtocolUsage.Child(item, "usage")) };
                    complete = item.GetProperty("delta").GetProperty("stop_reason").GetString() is "end_turn" or "tool_use" or "stop_sequence";
                    break;
                case "message_stop":
                    if (!complete) throw new InvalidOperationException("Provider did not finish its response.");
                    foreach (var part in pending.Values)
                        yield return new ModelUpdate(Tool: new ToolCall(part.Id, part.Name,
                            part.Arguments.Length == 0 ? part.Input.GetRawText() : part.Arguments.ToString()));
                    yield break;
                case "response.completed":
                    var completed = item.GetProperty("response");
                    yield return new ModelUpdate
                    {
                        Usage = ProtocolUsage.OpenAi(ProtocolUsage.Child(completed, "usage"), "input_tokens", "output_tokens"),
                        ResponseModel = ProtocolUsage.String(completed, "model"),
                        UpstreamId = ProtocolUsage.String(completed, "id")
                    };
                    foreach (var call in calls) yield return new ModelUpdate(Tool: call);
                    yield break;
                case "error":
                case "response.failed":
                case "response.incomplete":
                    throw new InvalidOperationException("Provider did not finish its response.");
            }
        }

        if (protocol != "generate-content" || !complete)
            throw new InvalidOperationException("Provider did not finish its response.");
        foreach (var call in calls) yield return new ModelUpdate(Tool: call);
    }

    private static IEnumerable<(string Role, object[] Content)> GroupMessages(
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

    private static JsonElement Arguments(ToolCall call)
    {
        try
        {
            var value = JsonSerializer.Deserialize<JsonElement>(call.Arguments);
            if (value.ValueKind == JsonValueKind.Object) return value;
        }
        catch (JsonException) { }
        return JsonSerializer.SerializeToElement(new { });
    }

    private static IEnumerable<object> ResponsesInput(AgentMessage message)
    {
        if (message.Role == "tool")
        {
            yield return new { type = "function_call_output", call_id = message.Call!.Id, output = message.Text };
            yield break;
        }
        if (message.Text.Length > 0)
            yield return new { role = message.Role, content = message.Text };
        foreach (var call in message.GetToolCalls())
            yield return new { type = "function_call", call_id = call.Id, name = call.Name, arguments = call.Arguments };
    }

    private static IEnumerable<object> AnthropicContent(AgentMessage message)
    {
        if (message.Role == "tool")
        {
            yield return new { type = "tool_result", tool_use_id = message.Call!.Id, content = message.Text,
                is_error = message.ToolError };
            yield break;
        }

        if (message.Text.Length > 0) yield return new { type = "text", text = message.Text };
        foreach (var call in message.GetToolCalls())
            yield return new { type = "tool_use", id = call.Id, name = call.Name, input = Arguments(call) };
    }

    private static IEnumerable<object> GoogleParts(AgentMessage message)
    {
        if (message.Role == "tool")
        {
            yield return new { functionResponse = new { name = message.Call!.Name, response = new { result = message.Text } } };
            yield break;
        }

        if (message.Text.Length > 0) yield return new { text = message.Text };
        foreach (var call in message.GetToolCalls())
        {
            var functionCall = new { name = call.Name, args = Arguments(call) };
            yield return call.ThoughtSignature is { } signature
                ? new { functionCall, thoughtSignature = signature }
                : (object)new { functionCall };
        }
    }
}

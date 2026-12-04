using System.Net.Http.Headers;
using System.Text.Json;
using MinGo.Agents.Core;

namespace MinGo.Agents.Providers;

public sealed record ModelSetting(string Id, string? Protocol, ModelProtocol[]? Protocols = null,
    string? Name = null, string? ProtocolSource = null, bool Enabled = true, bool? Discovered = null);
public sealed record ProviderSetting(string Id, string Kind, string? Endpoint,
    ModelSetting[] Models, bool EnableTools = true)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string CredentialScope => Kind == "compatible" ? Endpoint ?? "" : Kind;
}

public static class ProviderDirectory
{
    private static readonly string[] OpenCodeProtocols = ["chat", "responses", "messages", "generate-content"];

    public static string[] Protocols(string kind) => kind switch
    {
        "zen" or "opencode-go" => OpenCodeProtocols,
        "openai" => ["responses", "chat"],
        "deepseek" => ["chat", "responses", "messages"],
        "compatible" => ["chat"],
        _ => []
    };

    private static string OpenCodeBase(string kind) => kind == "zen"
        ? "https://opencode.ai/inference/" : "https://opencode.ai/inference/go/";

    public static string? Address(ProviderSetting provider) => provider.Kind switch
    {
        "compatible" => provider.Endpoint,
        "openai" => "https://api.openai.com/v1",
        "deepseek" => "https://api.deepseek.com",
        "zen" or "opencode-go" => OpenCodeBase(provider.Kind).TrimEnd('/'),
        _ => null
    };

    public static Uri Inference(ProviderSetting provider, string protocol, string model) => new(provider.Kind switch
    {
        "compatible" => provider.Endpoint!,
        "openai" => "https://api.openai.com/v1/" + OpenAiPath(protocol),
        "deepseek" => "https://api.deepseek.com/" + (protocol == "messages" ? "anthropic/v1/messages" : OpenAiPath(protocol)),
        _ => OpenCodeBase(provider.Kind) + (protocol switch
        {
            "messages" => "anthropic/v1/messages",
            "generate-content" => $"google/v1beta/models/{Uri.EscapeDataString(model)}:streamGenerateContent?alt=sse",
            _ => "openai/v1/" + OpenAiPath(protocol)
        })
    });

    private static string OpenAiPath(string protocol) => protocol == "responses" ? "responses" : "chat/completions";

    public static async Task<ModelSetting[]> DiscoverAsync(ProviderSetting provider, HttpClient http, string? key, CancellationToken ct)
    {
        var address = provider.Kind switch
        {
            "openai" => new Uri("https://api.openai.com/v1/models"),
            "deepseek" => new Uri("https://api.deepseek.com/models"),
            "compatible" => new Uri(new Uri(provider.Endpoint!), "../models"),
            _ => new Uri(OpenCodeBase(provider.Kind) + "v1/models")
        };

        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        if (!string.IsNullOrWhiteSpace(key)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (!json.RootElement.TryGetProperty("data", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new JsonException("Expected a model list.");

        return items.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object &&
                ReadString(item, "id") is { Length: > 0 } && ReadString(item, "type") is null or "chat")
            .Where(item => IsTextModel(provider.Kind, ReadString(item, "id")!))
            .Select(item => ReadModel(provider.Kind, item))
            .OfType<ModelSetting>()
            .DistinctBy(model => model.Id)
            .OrderBy(model => model.Name ?? model.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool IsTextModel(string kind, string id) => kind != "openai" ||
        !new[] { "text-embedding-", "omni-moderation-", "text-moderation-", "gpt-image-", "dall-e-",
            "whisper-", "tts-", "babbage-", "davinci-", "sora-" }.Any(prefix => id.StartsWith(prefix, StringComparison.Ordinal)) &&
        !id.Contains("-realtime", StringComparison.Ordinal) && !id.Contains("-transcribe", StringComparison.Ordinal) &&
        !id.Contains("-tts", StringComparison.Ordinal);

    private static ModelSetting? ReadModel(string kind, JsonElement item)
    {
        var id = ReadString(item, "id")!;
        var protocolOrder = Protocols(kind);
        var routes = new List<ModelProtocol>();
        if (item.TryGetProperty("api", out var apis) && apis.ValueKind == JsonValueKind.Object)
        {
            foreach (var api in apis.EnumerateObject())
            {
                var protocol = api.Name == "chat-completions" ? "chat" : api.Name;
                if (protocolOrder.Contains(protocol) && !routes.Any(route => route.Id == protocol))
                    routes.Add(ReadProtocol(protocol, item, api.Value));
            }
            if (routes.Count == 0 && apis.EnumerateObject().Any()) return null;
        }

        var source = routes.Count > 0 ? "provider" : "adapter";
        if (routes.Count == 0)
        {
            foreach (var protocol in ConventionalProtocols(kind, id))
            {
                var metadata = kind == "deepseek" && protocol == "messages"
                    ? Property(Property(item, "api_capabilities"), "anthropic_messages")
                    : default;
                routes.Add(ReadProtocol(protocol, item, metadata));
            }
        }

        return new ModelSetting(id, routes[0].Id, routes.ToArray(), ReadString(item, "name"), source, Discovered: true);
    }

    public static ModelSetting ResolveProtocols(string kind, ModelSetting model)
    {
        var routes = model.Protocols is { Length: > 0 }
            ? model.Protocols
            : ConventionalProtocols(kind, model.Id).Select(protocol => new ModelProtocol(protocol)).ToArray();
        if (routes.Length == 0 || routes.Any(route => route is null)) return model;

        var preferred = routes.Any(route => route.Id == model.Protocol) ? model.Protocol : routes[0].Id;
        return model with { Protocol = preferred, Protocols = routes, ProtocolSource =
            model.Protocols is { Length: > 0 } ? model.ProtocolSource : "adapter" };
    }

    private static string[] ConventionalProtocols(string kind, string model)
    {
        if (kind == "openai")
        {
            if (model.Contains("codex", StringComparison.OrdinalIgnoreCase)) return ["responses"];
            if (model.StartsWith("gpt-3.5", StringComparison.OrdinalIgnoreCase)) return ["chat"];
        }

        return Protocols(kind);
    }

    private static ModelProtocol ReadProtocol(string protocol, JsonElement model, JsonElement api)
    {
        var capabilities = Property(api, "capabilities");
        var modelCapabilities = Property(model, "capabilities");
        var tools = ReadBool(capabilities, "tool_call") ?? ReadBool(capabilities, "tools") ??
            ReadBool(modelCapabilities, "tool_call") ?? ReadBool(modelCapabilities, "tools");
        var modalities = Property(Property(api, "modalities"), "input");
        if (modalities.ValueKind == JsonValueKind.Undefined) modalities = Property(Property(model, "modalities"), "input");
        if (modalities.ValueKind == JsonValueKind.Undefined) modalities = Property(model, "input_modalities");
        var inputs = modalities.ValueKind == JsonValueKind.Array
            ? modalities.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.String).Select(p => p.GetString()!).ToArray()
            : null;
        return new ModelProtocol(protocol, ReadBool(capabilities, "streaming") ?? true, tools, inputs,
            ReadString(api, "system_prompt_update"), ReadString(api, "tool_update"));
    }

    private static JsonElement Property(JsonElement json, string key) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(key, out var value) ? value : default;

    private static string? ReadString(JsonElement json, string key) =>
        Property(json, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static bool? ReadBool(JsonElement json, string key) => Property(json, key).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };
}

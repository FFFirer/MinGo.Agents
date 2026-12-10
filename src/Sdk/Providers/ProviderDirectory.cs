using System.Text.Json;
using MinGo.Agents.Core;

namespace MinGo.Agents.Providers;

public sealed record ModelSetting(string Id, string? Protocol, ModelProtocol[]? Protocols = null,
    string? Name = null, string? ProtocolSource = null, bool Enabled = true, bool? Discovered = null)
{
    public string? ReasoningEffortOverride { get; init; }
    public int? ContextWindowOverride { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unavailable { get; init; }
}
public sealed record ProviderSetting(string Id, string Kind, string? Endpoint,
    ModelSetting[] Models, bool EnableTools = true, bool UseBaseAddress = false,
    bool DiscoverModels = true, string? ModelsEndpoint = null, string? Name = null,
    string? ChatEndpoint = null, string? ResponsesEndpoint = null, string? Authentication = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string CredentialScope => Kind.StartsWith("dashscope", StringComparison.Ordinal) ? $"{Kind}\n{Endpoint}" : Kind != "compatible" ? Kind :
        Authentication is null or "auto" ? Endpoint ?? "" : $"{Endpoint}\n{Authentication}";
}

public static class ProviderDirectory
{
    public sealed record ProviderType(string Name, string? Address, string[] Protocols)
    {
        public bool EditableEndpoints { get; init; }
        public string[]? AuthenticationModes { get; init; }
        public string[]? DirectEndpointProtocols { get; init; }
    }

    public static SupplierRegistry Suppliers { get; } = new([
        new OpenAiSupplier(), new DeepSeekSupplier(), new OpenCodeZenSupplier(),
        new OpenCodeGoSupplier(), new CompatibleSupplier(),
        new DashScopeSupplier(), new DashScopeSupplier("dashscope-intl"),
        new DashScopeSupplier("dashscope-us"), new DashScopeSupplier("dashscope-hk")
    ]);

    public static IReadOnlyDictionary<string, ProviderType> ListTypes() => Suppliers.ListTypes();

    public static string[] Protocols(string kind) =>
        Suppliers.Find(kind)?.Definition.Protocols.ToArray() ?? [];

    public static string[] Protocols(ProviderSetting provider) =>
        Suppliers.Find(provider.Kind)?.Protocols(provider) ?? [];

    public static ProtocolModelProvider Create(ProviderSetting provider, HttpClient http, Func<string?> apiKey,
        int? maxOutputTokens = null)
        => CreateClient(Suppliers.Get(provider.Kind), provider, http, apiKey, maxOutputTokens);

    public static ProtocolModelProvider CreateAuthenticated(ProviderSetting provider, HttpClient http,
        ICredentialResolver credentials, int? maxOutputTokens = null)
        => CreateAuthenticated(Suppliers.Get(provider.Kind), provider, http, credentials, maxOutputTokens);

    public static ProtocolModelProvider CreateAuthenticated(ISupplierAdapter supplier, ProviderSetting provider,
        HttpClient http, ICredentialResolver credentials, int? maxOutputTokens = null,
        IReadOnlyDictionary<string, IModelProtocol>? protocols = null)
        => CreateClient(supplier, provider, http, () => null, maxOutputTokens,
            supplier.Authenticate(provider, credentials), protocols);

    private static ProtocolModelProvider CreateClient(ISupplierAdapter supplier, ProviderSetting provider,
        HttpClient http, Func<string?> apiKey, int? maxOutputTokens,
        Func<HttpRequestMessage, CancellationToken, ValueTask>? authenticate = null,
        IReadOnlyDictionary<string, IModelProtocol>? protocols = null)
    {
        provider = provider with { Models = provider.Models.Select(model => ModelCapacityCatalog.Default.Apply(provider,
            ResolveProtocols(supplier, model))).ToArray() };
        if (supplier is DashScopeSupplier && provider.Models.Any(model => model.Protocol != "chat" || model.Protocols?.Any(route => route.Id != "chat") == true))
            throw new ArgumentException("DashScope currently supports the chat protocol only.");
        return new ProtocolModelProvider(provider.Id, http, provider.Models.ToDictionary(model => model.Id,
            model => new ModelRoute(model.Protocol!, model.ContextWindowOverride is { } window
                ? (model.Protocols is { Length: > 0 } ? model.Protocols : [new ModelProtocol(model.Protocol!)])
                    .Select(route => route with { ContextWindow = route.ContextWindow ?? window }).ToArray()
                : model.Protocols is { Length: > 0 } ? model.Protocols : null)),
            apiKey, (protocol, model) => supplier.Inference(provider, protocol, model),
            supplier.SendSession, provider.EnableTools, maxOutputTokens, supplier.ChatTokenParameter)
        {
            AuthenticateAsync = authenticate, IncludeUsage = supplier.IncludeChatUsage,
            DeepSeekThinking = supplier.Id == "deepseek",
            PreserveChatReasoning = supplier is DashScopeSupplier,
            ConfigureChatReasoning = supplier.ConfigureChatReasoning,
            ConnectionScope = supplier.Id + "\n" + supplier.Revision + "\n" + provider.CredentialScope,
            Protocols = protocols ?? ProtocolModelProvider.DefaultProtocols
        };
    }

    public static string? Address(ProviderSetting provider) => Suppliers.Find(provider.Kind)?.Address(provider);

    public static Uri Inference(ProviderSetting provider, string protocol, string model) =>
        Suppliers.Get(provider.Kind).Inference(provider, protocol, model);

    public static Task<ModelSetting[]> DiscoverAsync(ProviderSetting provider, HttpClient http, string? key, CancellationToken ct)
        => Suppliers.Get(provider.Kind).DiscoverAsync(provider, http, (request, _) =>
        {
            ConnectionAuthentication.ApplyBearer(request, key);
            return ValueTask.CompletedTask;
        }, ct);

    public static Task<ModelSetting[]> DiscoverAuthenticatedAsync(ProviderSetting provider, HttpClient http,
        ICredentialResolver credentials, CancellationToken ct)
        => DiscoverAuthenticatedAsync(Suppliers.Get(provider.Kind), provider, http, credentials, ct);

    public static Task<ModelSetting[]> DiscoverAuthenticatedAsync(ISupplierAdapter supplier, ProviderSetting provider,
        HttpClient http, ICredentialResolver credentials, CancellationToken ct)
        => supplier.DiscoverAsync(provider, http, supplier.Authenticate(provider, credentials), ct);

    internal static ModelSetting[] ReadStandardModels(ISupplierAdapter supplier, ProviderSetting provider, JsonElement items) =>
        items.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object &&
                ReadString(item, "id") is { Length: > 0 } && ReadString(item, "type") is null or "chat")
            .Where(item => supplier.IsTextModel(ReadString(item, "id")!))
            .Select(item => ReadModel(supplier, provider, item))
            .OfType<ModelSetting>()
            .DistinctBy(model => model.Id)
            .OrderBy(model => model.Name ?? model.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();


    private static ModelSetting? ReadModel(ISupplierAdapter supplier, ProviderSetting provider, JsonElement item)
    {
        var id = ReadString(item, "id")!;
        var protocolOrder = supplier.Protocols(provider);
        var routes = new List<ModelProtocol>();
        if (item.TryGetProperty("api", out var apis) && apis.ValueKind == JsonValueKind.Object)
        {
            foreach (var api in apis.EnumerateObject())
            {
                var protocol = api.Name == "chat-completions" ? "chat" : api.Name;
                if (protocolOrder.Contains(protocol) && !routes.Any(route => route.Id == protocol))
                    routes.Add(ReadProtocol(supplier, id, protocol, item, api.Value));
            }
            if (routes.Count == 0 && apis.EnumerateObject().Any()) return null;
        }

        var source = routes.Count > 0 ? "provider" : "adapter";
        if (routes.Count == 0)
        {
            foreach (var protocol in supplier.ConventionalProtocols(id, null))
                if (protocolOrder.Contains(protocol))
                    routes.Add(ReadProtocol(supplier, id, protocol, item, supplier.ProtocolMetadata(item, protocol)));
        }
        if (routes.Count == 0) return null;

        return new ModelSetting(id, routes[0].Id, routes.ToArray(), ReadString(item, "name"), source, Discovered: true);
    }

    public static ModelSetting ResolveProtocols(string kind, ModelSetting model) =>
        ResolveProtocols(Suppliers.Find(kind), model);

    public static ModelSetting ResolveProtocols(ISupplierAdapter? supplier, ModelSetting model)
    {
        var routes = model.Protocols is { Length: > 0 }
            ? model.Protocols
            : (supplier?.ConventionalProtocols(model.Id, model.Protocol) ?? [])
                .Select(protocol => new ModelProtocol(protocol)).ToArray();
        if (routes.Length == 0 || routes.Any(route => route is null)) return model;

        if (supplier is OpenAiSupplier)
            routes = routes.Select(route => route.ReasoningEfforts is null
                ? route with { ReasoningEfforts = OpenAiSupplier.DocumentedEfforts(model.Id, route.Id) }
                : route).ToArray();
        if (supplier is DashScopeSupplier)
            routes = routes.Select(route => route.ReasoningEfforts is null
                ? route with { ReasoningEfforts = DashScopeSupplier.Efforts(model.Id) } : route).ToArray();
        var preferred = routes.Any(route => route.Id == model.Protocol) ? model.Protocol : routes[0].Id;
        return model with { Protocol = preferred, Protocols = routes, ProtocolSource =
            model.Protocols is { Length: > 0 } ? model.ProtocolSource : "adapter" };
    }

    private static ModelProtocol ReadProtocol(ISupplierAdapter supplier, string id, string protocol, JsonElement model, JsonElement api)
    {
        var capabilities = Property(api, "capabilities");
        var modelCapabilities = Property(model, "capabilities");
        var tools = ReadBool(capabilities, "tool_call") ?? ReadBool(capabilities, "tools") ??
            ReadBool(Property(capabilities, "tools"), "supported") ??
            ReadBool(modelCapabilities, "tool_call") ?? ReadBool(modelCapabilities, "tools") ??
            ReadBool(Property(modelCapabilities, "tools"), "supported");
        var modalities = Property(Property(api, "modalities"), "input");
        if (modalities.ValueKind == JsonValueKind.Undefined) modalities = Property(Property(model, "modalities"), "input");
        if (modalities.ValueKind == JsonValueKind.Undefined) modalities = Property(model, "input_modalities");
        var inputs = modalities.ValueKind == JsonValueKind.Array
            ? modalities.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.String).Select(p => p.GetString()!).ToArray()
            : null;
        var efforts = ReadEfforts(supplier, id, protocol, model, api);
        var defaultEffort = ReadDefaultEffort(api) ?? ReadDefaultEffort(model);
        return new ModelProtocol(protocol, ReadBool(capabilities, "streaming") ?? true, tools, inputs,
            ReadString(api, "system_prompt_update"), ReadString(api, "tool_update"),
            ReadInt(api, "context_window") ?? ReadInt(api, "context_length") ?? ReadInt(api, "max_context_length") ??
                ReadInt(Property(api, "limit"), "context") ?? ReadInt(model, "context_window") ??
                ReadInt(model, "context_length") ?? ReadInt(model, "max_context_length") ??
                ReadInt(Property(model, "limit"), "context"),
            ReadInt(api, "max_output_tokens") ?? ReadInt(Property(api, "limit"), "output") ??
                ReadInt(model, "max_output_tokens") ?? ReadInt(Property(model, "limit"), "output"))
        {
            MaxInputTokens = ReadInt(api, "max_input_tokens") ?? ReadInt(Property(api, "limit"), "input") ??
                ReadInt(model, "max_input_tokens") ?? ReadInt(Property(model, "limit"), "input"),
            ReasoningEfforts = efforts,
            DefaultReasoningEffort = defaultEffort is not null && efforts?.Contains(defaultEffort) == true
                ? defaultEffort : null
        };
    }

    private static string? ReadDefaultEffort(JsonElement metadata)
    {
        var reasoning = Property(Property(metadata, "capabilities"), "reasoning");
        return ReadString(Property(metadata, "effort"), "default_level") ??
            ReadString(reasoning, "default_effort") ?? ReadString(reasoning, "default") ??
            ReadString(metadata, "default_reasoning_effort");
    }

    private static string[]? ReadEfforts(ISupplierAdapter supplier, string id, string protocol, JsonElement model, JsonElement api)
    {
        var reasoning = Property(Property(api, "capabilities"), "reasoning");
        if (reasoning.ValueKind == JsonValueKind.Undefined)
            reasoning = Property(Property(model, "capabilities"), "reasoning");
        if (reasoning.ValueKind == JsonValueKind.False || ReadBool(reasoning, "supported") == false)
            return [];

        var levels = Property(reasoning, "effort");
        if (levels.ValueKind != JsonValueKind.Array)
            levels = Property(Property(api, "effort"), "supported_levels");
        if (levels.ValueKind != JsonValueKind.Array)
            levels = Property(Property(model, "effort"), "supported_levels");
        if (levels.ValueKind != JsonValueKind.Array) levels = Property(model, "supported_reasoning_efforts");
        if (levels.ValueKind != JsonValueKind.Array)
            return supplier is OpenAiSupplier ? OpenAiSupplier.DocumentedEfforts(id, protocol) : null;

        var efforts = levels.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString()!)
            .Where(value => value.Length is > 0 and <= 32 && value != "default" && value.All(char.IsAsciiLetterOrDigit));
        if (protocol == "generate-content")
            efforts = efforts.Where(value => value is "minimal" or "low" or "medium" or "high");
        else if (supplier is DeepSeekSupplier || (protocol == "messages" && ReadBool(reasoning, "toggle") == true))
            efforts = efforts.Prepend("none");
        return efforts.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static JsonElement Property(JsonElement json, string key) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(key, out var value) ? value : default;

    private static string? ReadString(JsonElement json, string key) =>
        Property(json, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static int? ReadInt(JsonElement json, string key) =>
        Property(json, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) && number > 0
            ? number : null;

    private static bool? ReadBool(JsonElement json, string key) => Property(json, key).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };
}

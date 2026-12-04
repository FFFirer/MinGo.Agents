using System.Text.Json;
using MinGo.Agents.Core;

namespace MinGo.Agents.Providers;

public sealed record ModelSetting(string Id, string? Protocol, ModelProtocol[]? Protocols = null,
    string? Name = null, string? ProtocolSource = null, bool Enabled = true, bool? Discovered = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unavailable { get; init; }
}
public sealed record ProviderSetting(string Id, string Kind, string? Endpoint,
    ModelSetting[] Models, bool EnableTools = true, bool UseBaseAddress = false,
    bool DiscoverModels = true, string? ModelsEndpoint = null, string? Name = null,
    string? ChatEndpoint = null, string? ResponsesEndpoint = null, string? Authentication = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string CredentialScope => Kind != "compatible" ? Kind :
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
        new OpenCodeGoSupplier(), new CompatibleSupplier()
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
        return new ProtocolModelProvider(provider.Id, http, provider.Models.ToDictionary(model => model.Id,
            model => new ModelRoute(model.Protocol!, model.Protocols is { Length: > 0 } ? model.Protocols : null)),
            apiKey, (protocol, model) => supplier.Inference(provider, protocol, model),
            supplier.SendSession, provider.EnableTools, maxOutputTokens, supplier.ChatTokenParameter)
        {
            AuthenticateAsync = authenticate, IncludeUsage = supplier.IncludeChatUsage,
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
                    routes.Add(ReadProtocol(protocol, item, api.Value));
            }
            if (routes.Count == 0 && apis.EnumerateObject().Any()) return null;
        }

        var source = routes.Count > 0 ? "provider" : "adapter";
        if (routes.Count == 0)
        {
            foreach (var protocol in supplier.ConventionalProtocols(id, null))
                if (protocolOrder.Contains(protocol))
                    routes.Add(ReadProtocol(protocol, item, supplier.ProtocolMetadata(item, protocol)));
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

        var preferred = routes.Any(route => route.Id == model.Protocol) ? model.Protocol : routes[0].Id;
        return model with { Protocol = preferred, Protocols = routes, ProtocolSource =
            model.Protocols is { Length: > 0 } ? model.ProtocolSource : "adapter" };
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
            ReadString(api, "system_prompt_update"), ReadString(api, "tool_update"),
            ReadInt(api, "context_window") ?? ReadInt(model, "context_window"),
            ReadInt(api, "max_output_tokens") ?? ReadInt(model, "max_output_tokens"));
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

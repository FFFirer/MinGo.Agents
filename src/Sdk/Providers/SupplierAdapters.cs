using System.Text.Json;
using System.Text.RegularExpressions;

namespace MinGo.Agents.Providers;

public interface ISupplierAdapter
{
    string Id { get; }
    string Revision => "1";
    ProviderDirectory.ProviderType Definition { get; }
    bool SendSession { get; }
    bool IncludeChatUsage { get; }
    string ChatTokenParameter { get; }
    void ConfigureChatReasoning(string model, string? effort, IDictionary<string, object> body)
    { if (effort is not null) body["reasoning_effort"] = effort; }
    /// <summary>Inject the provider-native thinking toggle when a reasoning effort is set.</summary>
    bool DeepSeekThinking => false;
    /// <summary>Preserve private chat reasoning content for tool continuation replay.</summary>
    bool PreserveChatReasoning => false;
    /// <summary>Whether the disabled reasoning option ("none") is accepted even when inventory levels omit it.</summary>
    bool AcceptsNoneReasoningEffort => false;
    /// <summary>Provider configuration requires an explicit endpoint address.</summary>
    bool RequiresEndpoint => false;
    /// <summary>An explicitly configured endpoint must be a valid HTTP(S) base address.</summary>
    bool ValidatesExplicitEndpoint => false;
    /// <summary>Endpoint addresses must not carry query or fragment parts.</summary>
    bool RestrictsEndpointQuery => false;
    /// <summary>Provider configuration accepts custom chat/responses/models endpoint fields.</summary>
    bool AllowsCustomEndpoints => false;
    /// <summary>Default reasoning effort levels documented by the adapter when inventory metadata omits them.</summary>
    string[]? DocumentedEfforts(string model, string protocol) => null;
    /// <summary>Whether a model ID is valid for this provider kind.</summary>
    bool IsValidModelId(string id) => true;
    /// <summary>Whether reviewed capacity fallbacks may be applied for this provider's configured endpoint.</summary>
    bool UsesCapacityCatalog(ProviderSetting provider) => true;
    /// <summary>Provider-specific configuration rules validated while building the catalog.</summary>
    void ValidateSettings(ProviderSetting setting) { }
    /// <summary>Provider-specific rules over resolved model protocols and routes.</summary>
    void ValidateProvider(ProviderSetting provider) { }
    string? Address(ProviderSetting provider);
    string[] Protocols(ProviderSetting provider);
    string[] ConventionalProtocols(string model, string? preferred);
    bool IsTextModel(string id);
    JsonElement ProtocolMetadata(JsonElement model, string protocol);
    Uri Inference(ProviderSetting provider, string protocol, string model);
    Uri ModelsAddress(ProviderSetting provider);
    ModelSetting[] ReadModels(ProviderSetting provider, JsonElement items);
    Func<HttpRequestMessage, CancellationToken, ValueTask> Authenticate(ProviderSetting provider, ICredentialResolver credentials);
    Task<ModelSetting[]> DiscoverAsync(ProviderSetting provider, HttpClient http,
        Func<HttpRequestMessage, CancellationToken, ValueTask> authenticate, CancellationToken ct);
}

public sealed class SupplierRegistry(IEnumerable<ISupplierAdapter> suppliers)
{
    private readonly IReadOnlyDictionary<string, ISupplierAdapter> adapters =
        suppliers.ToDictionary(supplier => supplier.Id, StringComparer.Ordinal);

    public IEnumerable<ISupplierAdapter> Adapters => adapters.Values;

    public ISupplierAdapter? Find(string? id) => id is null ? null : adapters.GetValueOrDefault(id);
    public ISupplierAdapter Get(string id) => Find(id) ?? throw new ArgumentException($"Unknown supplier '{id}'.", nameof(id));

    public IReadOnlyDictionary<string, ProviderDirectory.ProviderType> ListTypes() =>
        adapters.ToDictionary(entry => entry.Key, entry => entry.Value.Definition with
        {
            Protocols = [.. entry.Value.Definition.Protocols]
        });
}

public abstract class SupplierAdapter(string id, string name, string? address, params string[] protocols) : ISupplierAdapter
{
    public string Id => id;
    public virtual ProviderDirectory.ProviderType Definition => new(name, address, [.. protocols]);
    public virtual bool SendSession => false;
    public virtual bool IncludeChatUsage => false;
    public virtual string ChatTokenParameter => "max_tokens";
    public virtual void ConfigureChatReasoning(string model, string? effort, IDictionary<string, object> body)
    { if (effort is not null) body["reasoning_effort"] = effort; }
    public virtual bool DeepSeekThinking => false;
    public virtual bool PreserveChatReasoning => false;
    public virtual bool AcceptsNoneReasoningEffort => false;
    public virtual bool RequiresEndpoint => false;
    public virtual bool ValidatesExplicitEndpoint => false;
    public virtual bool RestrictsEndpointQuery => false;
    public virtual bool AllowsCustomEndpoints => false;
    public virtual string[]? DocumentedEfforts(string model, string protocol) => null;
    public virtual bool IsValidModelId(string id) => true;
    public virtual bool UsesCapacityCatalog(ProviderSetting provider) => true;
    public virtual void ValidateSettings(ProviderSetting setting) { }
    public virtual void ValidateProvider(ProviderSetting provider) { }
    public virtual string? Address(ProviderSetting provider) => address;
    public virtual string[] Protocols(ProviderSetting provider) => [.. protocols];
    public virtual string[] ConventionalProtocols(string model, string? preferred) => [.. protocols];
    public virtual bool IsTextModel(string id) => true;
    public virtual JsonElement ProtocolMetadata(JsonElement model, string protocol) => default;
    public virtual Uri Inference(ProviderSetting provider, string protocol, string model) =>
        new(BaseUri(provider), protocol == "responses" ? "responses" : "chat/completions");
    public virtual Uri ModelsAddress(ProviderSetting provider) => new(BaseUri(provider), "models");
    public virtual ModelSetting[] ReadModels(ProviderSetting provider, JsonElement items) =>
        ProviderDirectory.ReadStandardModels(this, provider, items);
    public virtual async Task<ModelSetting[]> DiscoverAsync(ProviderSetting provider, HttpClient http,
        Func<HttpRequestMessage, CancellationToken, ValueTask> authenticate, CancellationToken ct)
    {
        if (!provider.DiscoverModels) return [];
        using var request = new HttpRequestMessage(HttpMethod.Get, ModelsAddress(provider));
        await authenticate(request, ct);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        if (json.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("data", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new JsonException("Expected a model list.");
        if (json.RootElement.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True)
            throw new JsonException("The provider returned an incomplete model list.");
        return ReadModels(provider, items);
    }
    public virtual Func<HttpRequestMessage, CancellationToken, ValueTask> Authenticate(
        ProviderSetting provider, ICredentialResolver credentials) =>
        new ConnectionAuthentication(provider, credentials, Address(provider)!, "bearer").ApplyAsync;

    protected Uri BaseUri(ProviderSetting provider) => new(Address(provider)!.TrimEnd('/') + "/");
}

public sealed class OpenAiSupplier() : SupplierAdapter("openai", "OpenAI", "https://api.openai.com/v1", "responses", "chat")
{
    // OpenAI's model inventory does not currently include reasoning effort metadata.
    public override string[]? DocumentedEfforts(string model, string protocol) => KnownEfforts(model, protocol);
    internal static string[] KnownEfforts(string model, string protocol)
    {
        var id = Regex.Replace(model, @"-\d{4}-\d{2}-\d{2}$", "");
        return id switch
        {
            "gpt-6-astra" or "gpt-6.1-sol" or "gpt-6.2-astra" or "gpt-6.2-sol" =>
                ["low", "medium", "high", "xhigh", "max"],
            "gpt-6.1-terra" or "gpt-6-sol" or "gpt-6-luna" or "gpt-5.6" or
                "gpt-5.6-sol" or "gpt-5.6-terra" or "gpt-5.6-luna" => ["none", "low", "medium", "high", "xhigh", "max"],
            "gpt-5.2" or "gpt-5.4" or "gpt-5.4-mini" or "gpt-5.4-nano" or "gpt-5.5" =>
                ["none", "low", "medium", "high", "xhigh"],
            "gpt-5.1" => ["none", "low", "medium", "high"],
            "gpt-5" or "gpt-5-mini" or "gpt-5-nano" => ["minimal", "low", "medium", "high"],
            "gpt-5-codex" or "gpt-5.1-codex" => ["low", "medium", "high"],
            "gpt-5.1-codex-max" or "gpt-5.2-codex" or "gpt-5.3-codex" => ["low", "medium", "high", "xhigh"],
            "gpt-5-pro" when protocol == "responses" => ["high"],
            "gpt-5.2-pro" or "gpt-5.4-pro" when protocol == "responses" => ["medium", "high", "xhigh"],
            "o1" or "o3" or "o3-mini" or "o4-mini" => ["low", "medium", "high"],
            _ => []
        };
    }

    public override string ChatTokenParameter => "max_completion_tokens";
    public override bool IncludeChatUsage => true;

    public override string[] ConventionalProtocols(string model, string? preferred)
    {
        if (model.Contains("codex", StringComparison.OrdinalIgnoreCase) ||
            model.Contains("-pro", StringComparison.OrdinalIgnoreCase) && !model.Contains("-preview", StringComparison.OrdinalIgnoreCase))
            return ["responses"];
        if (model.StartsWith("gpt-3.5", StringComparison.OrdinalIgnoreCase)) return ["chat"];
        return base.ConventionalProtocols(model, preferred);
    }
    public override bool IsTextModel(string id) =>
        !new[] { "text-embedding-", "omni-moderation-", "text-moderation-", "gpt-image-", "dall-e-",
            "whisper-", "tts-", "babbage-", "davinci-", "sora-" }.Any(prefix => id.StartsWith(prefix, StringComparison.Ordinal)) &&
        !id.Contains("-realtime", StringComparison.Ordinal) && !id.Contains("-transcribe", StringComparison.Ordinal) &&
        !id.Contains("-tts", StringComparison.Ordinal);

}

public sealed class DeepSeekSupplier() : SupplierAdapter("deepseek", "DeepSeek", "https://api.deepseek.com", "chat", "responses", "messages")
{
    public override bool IncludeChatUsage => true;
    public override bool DeepSeekThinking => true;
    public override bool AcceptsNoneReasoningEffort => true;

    public override Uri Inference(ProviderSetting provider, string protocol, string model) =>
        protocol == "messages" ? new(BaseUri(provider), "anthropic/v1/messages") : base.Inference(provider, protocol, model);

    public override JsonElement ProtocolMetadata(JsonElement model, string protocol) =>
        protocol == "messages" && model.TryGetProperty("api_capabilities", out var capabilities) &&
        capabilities.ValueKind == JsonValueKind.Object && capabilities.TryGetProperty("anthropic_messages", out var messages)
            ? messages : default;
}

public abstract class OpenCodeSupplier(string id, string name, string address)
    : SupplierAdapter(id, name, address, "chat", "responses", "messages", "generate-content")
{
    public override bool SendSession => true;
    public override bool IsValidModelId(string id) => Regex.IsMatch(id, @"\A[A-Za-z0-9][A-Za-z0-9._-]*\z");
    public override Uri ModelsAddress(ProviderSetting provider) => new(BaseUri(provider), "v1/models");

    public override async Task<ModelSetting[]> DiscoverAsync(ProviderSetting provider, HttpClient http,
        Func<HttpRequestMessage, CancellationToken, ValueTask> authenticate, CancellationToken ct)
    {
        var models = await base.DiscoverAsync(provider, http, authenticate, ct);
        if (!models.Any(model => model.Protocols?.Any(protocol => protocol.ReasoningEfforts is null || protocol.ContextWindow is null) == true))
            return models;

        // The Console inventory can provide capability details absent from the inference inventory.
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseUri(provider), "/console/api/v1/models"));
        await authenticate(request, ct);
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return models;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var providerId = Id == "zen" ? "opencode" : Id;
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty(providerId, out var entry) || entry.ValueKind != JsonValueKind.Object ||
                !entry.TryGetProperty("models", out var details) || details.ValueKind != JsonValueKind.Object)
                return models;

            var catalog = ReadModels(provider, JsonSerializer.SerializeToElement(
                details.EnumerateObject().Select(model => model.Value).ToArray())).ToDictionary(model => model.Id);
            return models.Select(model => !catalog.TryGetValue(model.Id, out var detailed) ? model : model with
            {
                Protocols = model.Protocols?.Select(route =>
                {
                    var extra = detailed.Protocols?.FirstOrDefault(p => p.Id == route.Id);
                    return extra is null ? route : route with
                    {
                        ContextWindow = route.ContextWindow ?? extra.ContextWindow,
                        MaxOutputTokens = route.MaxOutputTokens ?? extra.MaxOutputTokens,
                        MaxInputTokens = route.MaxInputTokens ?? extra.MaxInputTokens,
                        ReasoningEfforts = route.ReasoningEfforts ?? extra.ReasoningEfforts,
                        DefaultReasoningEffort = route.DefaultReasoningEffort ?? extra.DefaultReasoningEffort
                    };
                }).ToArray()
            }).ToArray();
        }
        catch (HttpRequestException) { return models; }
        catch (JsonException) { return models; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return models; }
    }

    public override Uri Inference(ProviderSetting provider, string protocol, string model) => new(BaseUri(provider), protocol switch
    {
        "messages" => "anthropic/v1/messages",
        "generate-content" => $"google/v1beta/models/{Uri.EscapeDataString(model)}:streamGenerateContent?alt=sse",
        "responses" => "openai/v1/responses",
        _ => "openai/v1/chat/completions"
    });
}

public sealed class OpenCodeZenSupplier()
    : OpenCodeSupplier("zen", "OpenCode Zen", "https://opencode.ai/inference");

public sealed class OpenCodeGoSupplier()
    : OpenCodeSupplier("opencode-go", "OpenCode Go", "https://opencode.ai/inference/go");

public sealed class CompatibleSupplier() : SupplierAdapter("compatible", "OpenAI 兼容", null, "chat", "responses")
{
    public override bool RequiresEndpoint => true;
    public override bool AllowsCustomEndpoints => true;
    public override ProviderDirectory.ProviderType Definition => base.Definition with
    {
        EditableEndpoints = true, AuthenticationModes = ["auto", "none", "bearer", "api-key"],
        DirectEndpointProtocols = ["chat"]
    };

    public override string? Address(ProviderSetting provider) => provider.Endpoint;
    public override string[] Protocols(ProviderSetting provider) => provider.UseBaseAddress ? base.Protocols(provider) : ["chat"];
    public override string[] ConventionalProtocols(string model, string? preferred) =>
        preferred == "responses" ? ["responses"] : ["chat"];

    public override Uri Inference(ProviderSetting provider, string protocol, string model)
    {
        if (!provider.UseBaseAddress) return new(provider.Endpoint!);
        return (protocol == "responses" ? provider.ResponsesEndpoint : provider.ChatEndpoint) is { } configured
            ? new(configured)
            : base.Inference(provider, protocol, model);
    }

    public override Uri ModelsAddress(ProviderSetting provider) =>
        provider.ModelsEndpoint is { } configured ? new(configured) :
        provider.UseBaseAddress ? base.ModelsAddress(provider) : new(new Uri(provider.Endpoint!), "../models");

    public override Func<HttpRequestMessage, CancellationToken, ValueTask> Authenticate(
        ProviderSetting provider, ICredentialResolver credentials) =>
        new ConnectionAuthentication(provider, credentials, Address(provider)!, provider.Authentication ?? "auto").ApplyAsync;
}

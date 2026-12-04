using System.Text.Json;

namespace MinGo.Agents.Providers;

public interface ISupplierAdapter
{
    string Id { get; }
    string Revision => "1";
    ProviderDirectory.ProviderType Definition { get; }
    bool SendSession { get; }
    bool IncludeChatUsage { get; }
    string ChatTokenParameter { get; }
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
    public override string ChatTokenParameter => "max_completion_tokens";
    public override bool IncludeChatUsage => true;

    public override string[] ConventionalProtocols(string model, string? preferred)
    {
        if (model.Contains("codex", StringComparison.OrdinalIgnoreCase)) return ["responses"];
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
    public override Uri ModelsAddress(ProviderSetting provider) => new(BaseUri(provider), "v1/models");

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

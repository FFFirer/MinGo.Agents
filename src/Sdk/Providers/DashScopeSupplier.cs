using System.Text.Json;

namespace MinGo.Agents.Providers;

/// <summary>DashScope chat inference and its native, fully paged model inventory.</summary>
public sealed class DashScopeSupplier : SupplierAdapter
{
    public DashScopeSupplier(string region = "dashscope") : base(region, Name(region), Endpoint(region), "chat") { }
    private static string Name(string region) => "DashScope · " + (region switch
    { "dashscope" => "北京", "dashscope-intl" => "新加坡", "dashscope-us" => "弗吉尼亚", "dashscope-hk" => "香港", _ => throw new ArgumentException("Unknown DashScope region.") });
    private static string Endpoint(string region) => "https://" + (region switch
    { "dashscope" => "dashscope.aliyuncs.com", "dashscope-intl" => "dashscope-intl.aliyuncs.com", "dashscope-us" => "dashscope-us.aliyuncs.com", "dashscope-hk" => "cn-hongkong.dashscope.aliyuncs.com", _ => throw new ArgumentException("Unknown DashScope region.") }) + "/compatible-mode/v1";
    public override bool IncludeChatUsage => true;
    public override bool PreserveChatReasoning => true;
    public override bool ValidatesExplicitEndpoint => true;
    public override bool RestrictsEndpointQuery => true;
    public override bool AllowsCustomEndpoints => true;
    public override bool UsesCapacityCatalog(ProviderSetting provider) =>
        provider.Endpoint is null || string.Equals(provider.Endpoint.TrimEnd('/'), Definition.Address?.TrimEnd('/'), StringComparison.Ordinal);
    public override string[]? DocumentedEfforts(string model, string protocol) => Efforts(model);
    public override void ValidateSettings(ProviderSetting setting)
    {
        if (setting.ChatEndpoint is not null || setting.ResponsesEndpoint is not null ||
            setting.ModelsEndpoint is not null && setting.Endpoint is null)
            throw new ArgumentException("DashScope 使用基础地址与同源模型清单地址。");
    }
    public override void ValidateProvider(ProviderSetting provider)
    {
        if (provider.Models.Any(model => model.Protocol != "chat" || model.Protocols?.Any(route => route.Id != "chat") == true))
            throw new ArgumentException("DashScope currently supports the chat protocol only.");
    }
    public override string[] ConventionalProtocols(string model, string? preferred) => preferred is null or "chat"
        ? ["chat"] : throw new ArgumentException("DashScope currently supports the chat protocol only.");
    public override string? Address(ProviderSetting provider) => provider.Endpoint ?? base.Address(provider);
    public override Uri ModelsAddress(ProviderSetting provider)
    {
        if (provider.ModelsEndpoint is { } address) return new(address);
        var root = BaseUri(provider).AbsoluteUri;
        const string suffix = "compatible-mode/v1/";
        if (!root.EndsWith(suffix, StringComparison.Ordinal))
            throw new ArgumentException("DashScope base address must end in compatible-mode/v1, or provide a model inventory address.");
        return new(root[..^suffix.Length] + "api/v1/models");
    }
    public static string[]? Efforts(string model) => model switch
    {
        "qwen3-32b" or "qwen3.5-plus" => ["none", "high"],
        "qwen3.8-max" => ["none", "low", "medium", "xhigh"],
        _ => null
    };
    public override void ConfigureChatReasoning(string model, string? effort, IDictionary<string, object> body)
    {
        if (effort is null) return;
        if (Efforts(model)?.Contains(effort) != true) throw new ArgumentException("Unverified DashScope reasoning mode.");
        body.Remove("reasoning_effort");
        body["enable_thinking"] = effort != "none";
        if (model == "qwen3.8-max" && effort != "none") body["reasoning_effort"] = effort;
    }
    public override async Task<ModelSetting[]> DiscoverAsync(ProviderSetting provider, HttpClient http,
        Func<HttpRequestMessage, CancellationToken, ValueTask> authenticate, CancellationToken ct)
    {
        if (!provider.DiscoverModels) return [];
        var collected = new Dictionary<string, ModelSetting>(StringComparer.Ordinal);
        var uri = ModelsAddress(provider); var count = 0;
        for (var page = 1; page <= 1000; page++)
        {
            var separator = uri.Query.Length == 0 ? "?" : "&";
            using var request = new HttpRequestMessage(HttpMethod.Get, uri + separator + $"page_no={page}&page_size=100&capabilities=TG");
            await authenticate(request, ct);
            using var response = await http.SendAsync(request, ct); response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True ||
                !root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Object || !output.TryGetProperty("models", out var items) || items.ValueKind != JsonValueKind.Array ||
                !output.TryGetProperty("total", out var totalValue) || totalValue.ValueKind != JsonValueKind.Number || !totalValue.TryGetInt32(out var total) || total < 0 ||
                !output.TryGetProperty("page_no", out var pageValue) || pageValue.ValueKind != JsonValueKind.Number || !pageValue.TryGetInt32(out var actualPage) || actualPage != page)
                throw new JsonException("Invalid DashScope model page.");
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(model.GetString()))
                    throw new JsonException("Invalid DashScope model ID.");
                var id = model.GetString()!;
                int? Limit(string name) => item.TryGetProperty("model_info", out var limits) && limits.ValueKind == JsonValueKind.Object &&
                    limits.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var limit) && limit > 0 ? limit : null;
                var tools = item.TryGetProperty("features", out var features) && features.ValueKind == JsonValueKind.Array
                    ? features.EnumerateArray().Any(feature => feature.ValueKind == JsonValueKind.String && feature.GetString() == "function-calling") : (bool?)null;
                var inputs = item.TryGetProperty("inference_metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("request_modality", out var modalities) && modalities.ValueKind == JsonValueKind.Array
                    ? modalities.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!.ToLowerInvariant()).ToArray() : null;
                int? Conservative(string normal, string thinking) => Limit(normal) is { } ordinary && Limit(thinking) is { } reasoning
                    ? Math.Min(ordinary, reasoning) : Limit(normal) ?? Limit(thinking);
                var route = new ModelProtocol("chat", Tools: tools, InputModalities: inputs, ContextWindow: Limit("context_window"), MaxOutputTokens: Conservative("max_output_tokens", "reasoning_max_output_tokens"))
                { MaxInputTokens = Conservative("max_input_tokens", "reasoning_max_input_tokens"), ReasoningEfforts = Efforts(id) };
                collected.TryAdd(id, new(id, "chat", [route], ProtocolSource: "provider", Discovered: true));
            }
            count += items.GetArrayLength();
            if (count >= total) return collected.Values.OrderBy(model => model.Id, StringComparer.Ordinal).ToArray();
            if (items.GetArrayLength() == 0) throw new JsonException("Incomplete DashScope inventory.");
        }
        throw new JsonException("DashScope inventory exceeded page limit.");
    }
}

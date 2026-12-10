using System.Text.Json;

namespace MinGo.Agents.Providers;

public sealed record ModelCapacityEntry(string Supplier, string Model, string Protocol, int ContextWindow,
    int? MaxInputTokens, int MaxOutputTokens, string Source, DateOnly CheckedOn);

/// <summary>Reviewed, exact-match capacity fallbacks. Never discovers models or owns credentials.</summary>
public sealed class ModelCapacityCatalog
{
    private readonly IReadOnlyDictionary<(string, string, string), ModelCapacityEntry> entries;
    public static ModelCapacityCatalog Default { get; } = LoadBundled();
    private static ModelCapacityCatalog LoadBundled()
    {
        using var reader = new StreamReader(typeof(ModelCapacityCatalog).Assembly.GetManifestResourceStream("MinGo.Agents.Providers.model-capacities.json")!);
        return FromJson(reader.ReadToEnd());
    }
    public static ModelCapacityCatalog FromJson(string json)
    {
        var entries = JsonSerializer.Deserialize<ModelCapacityEntry[]>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow }) ?? throw new JsonException("Missing capacity catalog.");
        return new(entries);
    }
    public ModelCapacityCatalog(IEnumerable<ModelCapacityEntry> entries)
    {
        this.entries = entries.Select(entry =>
        {
            if (string.IsNullOrWhiteSpace(entry.Supplier) || entry.Supplier == "compatible" || string.IsNullOrWhiteSpace(entry.Model) ||
                string.IsNullOrWhiteSpace(entry.Protocol) || entry.ContextWindow < 1024 || entry.MaxInputTokens is <= 0 ||
                entry.MaxOutputTokens <= 0 || entry.MaxOutputTokens >= entry.ContextWindow || entry.MaxInputTokens > entry.ContextWindow ||
                !Uri.TryCreate(entry.Source, UriKind.Absolute, out var source) || source.Scheme != "https" || source.UserInfo.Length > 0 || source.Query.Length > 0 ||
                entry.CheckedOn == default)
                throw new ArgumentException("Invalid reviewed capacity entry.");
            return entry;
        }).ToDictionary(entry => (entry.Supplier, entry.Model, entry.Protocol));
    }
    public ModelSetting Apply(ProviderSetting provider, ModelSetting model)
    {
        // An arbitrary proxy, even if given the native kind, is not proof of upstream capacity.
        var supplier = ProviderDirectory.Suppliers.Find(provider.Kind);
        var trusted = supplier is not null && (provider.Endpoint is null || supplier is not DashScopeSupplier ||
            string.Equals(provider.Endpoint.TrimEnd('/'), supplier.Definition.Address?.TrimEnd('/'), StringComparison.Ordinal));
        return model with { Protocols = model.Protocols?.Select(route =>
        {
            var old = route.CatalogFields ?? [];
            var window = old.Contains("context_window") ? null : route.ContextWindow;
            var input = old.Contains("max_input_tokens") ? null : route.MaxInputTokens;
            var output = old.Contains("max_output_tokens") ? null : route.MaxOutputTokens;
            var fields = new List<string>();
            ModelCapacityEntry? entry = null;
            if (trusted) entries.TryGetValue((provider.Kind, model.Id, route.Id), out entry);
            if (entry is not null)
            {
                if (window is null && model.ContextWindowOverride is null) { window = entry.ContextWindow; fields.Add("context_window"); }
                if (input is null && entry.MaxInputTokens is { } cap) { input = cap; fields.Add("max_input_tokens"); }
                if (output is null) { output = entry.MaxOutputTokens; fields.Add("max_output_tokens"); }
            }
            return route with { ContextWindow = window, MaxInputTokens = input, MaxOutputTokens = output,
                CatalogFields = fields.ToArray(), CapacitySource = fields.Count > 0 ? entry!.Source : null,
                CapacityCheckedOn = fields.Count > 0 ? entry!.CheckedOn.ToString("yyyy-MM-dd") : null };
        }).ToArray() };
    }
}

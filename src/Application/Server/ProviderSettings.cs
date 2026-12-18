using System.Text.Json;
using Microsoft.Extensions.Options;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;
using MinGo.Agents.Providers;

/// <summary>Provider instance settings: protocol defaults, persistence and coordinated publishing.</summary>
internal sealed class ProviderSettings
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string path;
    private readonly string snapshotPath;
    private readonly HttpClient http;
    private readonly ProviderCredentials credentials;
    private readonly SupplierRegistry suppliers;
    private readonly IReadOnlyDictionary<string, IModelProtocol> protocols;
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private volatile ProviderSetting[] current;
    private readonly ProviderModelDirectory models;
    private readonly ProviderProbe probe;

    public sealed record ModelRefresh(DateTimeOffset? LastSuccess, string? Error);

    internal HttpClient Http => http;
    internal ProviderCredentials Credentials => credentials;
    internal SupplierRegistry Suppliers => suppliers;
    internal IReadOnlyDictionary<string, IModelProtocol> Protocols => protocols;
    internal SemaphoreSlim WriteLock => writeLock;
    internal string SnapshotPath => snapshotPath;

    public ProviderSettings(IOptions<AgentOptions> options, IWebHostEnvironment environment, HttpClient http, ProviderCredentials credentials,
        SupplierRegistry suppliers, IReadOnlyDictionary<string, IModelProtocol> protocols)
    {
        this.http = http;
        this.credentials = credentials;
        this.suppliers = suppliers;
        this.protocols = protocols;
        path = Path.GetFullPath(options.Value.ProviderSettingsPath, environment.ContentRootPath);
        snapshotPath = path + ".models";
        models = new(this);
        probe = new(this);
        models.Load(snapshotPath);
        current = File.Exists(path)
            ? JsonSerializer.Deserialize<ProviderSetting[]>(File.ReadAllText(path), Json) ?? []
            : options.Value.Providers.Select(provider => new ProviderSetting(
                provider.Key, provider.Value.Kind, provider.Value.Endpoint,
                provider.Value.Models.Select(model => new ModelSetting(model, null)).ToArray())).ToArray();
        current = ResolveProtocols(current);
    }

    internal ProviderSetting[] ResolveProtocols(ProviderSetting[] settings) => settings.Select(provider =>
    {
        if (provider?.Models is not { } models) return provider!;
        var supplier = suppliers.Find(provider.Kind);
        return provider with
        {
            Models = models.Select(model => string.IsNullOrWhiteSpace(model?.Id)
                ? model! : ModelCapacityCatalog.Default.Apply(supplier, provider,
                    ProviderDirectory.ResolveProtocols(supplier, model with { Unavailable = false }))).ToArray()
        };
    }).ToArray();

    public ProviderSetting[] Current => current;

    public ProviderSettings.ModelRefresh? RefreshStatus(ProviderSetting provider) => models.RefreshStatus(provider);

    public ModelSetting[] ViewModels(ProviderSetting provider) => models.ViewModels(provider);

    public (ModelProviderRegistration[] Providers, AgentModel[] Models) Build(ProviderSetting[] settings) =>
        ProviderCatalogBuilder.Build(settings, suppliers, protocols, http, credentials, ViewModels);

    public Task<ModelSetting[]> DiscoverAsync(ProviderSetting provider, AgentRuntime runtime, CancellationToken ct) =>
        models.DiscoverAsync(provider, runtime, ct);

    public string? Address(ProviderSetting provider) => suppliers.Find(provider.Kind)?.Address(provider);

    public bool HasCredential(ProviderSetting provider) => credentials.Has(provider.Id, provider.CredentialScope);

    public async Task<bool> SetCredentialAsync(string id, string? secret, CancellationToken ct)
    {
        await writeLock.WaitAsync(ct);
        try
        {
            var provider = current.FirstOrDefault(p => p.Id == id);
            if (provider is null) return false;
            credentials.Set(provider.Id, provider.CredentialScope, ProviderProbe.ValidateCredential(provider, secret, clear: false));
            return true;
        }
        finally { writeLock.Release(); }
    }

    public Task<ModelSetting[]> ProbeAsync(ProviderSetting draft, string? secret, bool clear, CancellationToken ct) =>
        probe.ProbeAsync(draft, secret, clear, ct);

    public Task ProbeInferenceAsync(ProviderSetting draft, ModelSetting model, string? secret, bool clear, CancellationToken ct) =>
        probe.ProbeInferenceAsync(draft, model, secret, clear, ct);

    public async Task<ProviderSetting?> SaveOneAsync(ProviderSetting provider, bool create, string? secret, bool clear,
        AgentRuntime runtime, CancellationToken ct)
    {
        await writeLock.WaitAsync(ct);
        try
        {
            var existing = current.FirstOrDefault(p => string.Equals(p.Id, provider.Id, StringComparison.OrdinalIgnoreCase));
            if (create && existing is not null) throw new ArgumentException("提供商 ID 已存在。");
            if (!create && (existing is null || existing.Id != provider.Id)) return null;

            var proposed = create ? [..current, provider] : current.Select(p => p.Id == provider.Id ? provider : p).ToArray();
            var settings = ResolveProtocols(proposed);
            var catalog = BuildCatalog(settings);
            var updated = settings.Single(p => p.Id == provider.Id);
            secret = ProviderProbe.ValidateCredential(updated, secret, clear);
            if (existing is not null && existing.CredentialScope != updated.CredentialScope)
                credentials.Migrate(existing);
            var changeCredential = secret is not null || clear;
            var previous = changeCredential ? credentials.Get(updated.Id, updated.CredentialScope) : null;
            if (changeCredential) credentials.Set(updated.Id, updated.CredentialScope, secret);
            try { await PublishAsync(settings, catalog, runtime, ct); }
            catch
            {
                if (changeCredential) credentials.Set(updated.Id, updated.CredentialScope, previous);
                throw;
            }
            return updated;
        }
        finally { writeLock.Release(); }
    }

    public async Task<bool> RemoveAsync(string id, AgentRuntime runtime, CancellationToken ct)
    {
        await writeLock.WaitAsync(ct);
        try
        {
            var settings = current.Where(provider => provider.Id != id).ToArray();
            if (settings.Length == current.Length) return false;
            await PublishWithCredentialCleanupAsync(settings, runtime, ct);
            return true;
        }
        finally { writeLock.Release(); }
    }

    public async Task SaveAsync(ProviderSetting[] settings, AgentRuntime runtime, CancellationToken ct)
    {
        await writeLock.WaitAsync(ct);
        try
        {
            settings = ResolveProtocols(settings);
            await PublishWithCredentialCleanupAsync(settings, runtime, ct);
        }
        finally { writeLock.Release(); }
    }

    private async Task PublishWithCredentialCleanupAsync(ProviderSetting[] settings, AgentRuntime runtime, CancellationToken ct)
    {
        var catalog = BuildCatalog(settings);
        var next = settings.ToDictionary(provider => provider.Id, StringComparer.Ordinal);
        var removed = current.Where(provider => !next.ContainsKey(provider.Id));
        foreach (var provider in current)
            if (next.TryGetValue(provider.Id, out var updated) && updated.CredentialScope != provider.CredentialScope)
                credentials.Migrate(provider);

        var backup = credentials.RemoveAll(removed);
        try { await PublishAsync(settings, catalog, runtime, ct); }
        catch
        {
            credentials.Restore(backup);
            throw;
        }
    }

    internal AgentModelCatalog BuildCatalog(ProviderSetting[] settings)
    {
        var (providers, models) = Build(settings);
        return new AgentModelCatalog(providers, models);
    }

    private async Task PublishAsync(ProviderSetting[] settings, AgentModelCatalog catalog, AgentRuntime runtime, CancellationToken ct)
    {
        await WriteJsonAsync(path, settings, ct);
        runtime.SetModelCatalog(catalog);
        current = settings;
        models.Prune(settings);
    }

    internal static async Task WriteJsonAsync<T>(string destination, T value, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temp = destination + ServerConstants.TemporaryFileSuffix;
        try
        {
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(value, Json), ct);
            File.Move(temp, destination, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}

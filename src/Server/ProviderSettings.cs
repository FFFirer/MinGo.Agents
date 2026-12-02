using System.Text.Json;
using System.Text.RegularExpressions;
using MinGo.Agents.Core;

internal sealed record ModelSetting(string Id, string? Protocol, ModelProtocol[]? Protocols = null,
    string? Name = null, string? ProtocolSource = null, bool Enabled = true, bool? Discovered = null);
internal sealed record ProviderSetting(string Id, string Kind, string? Endpoint,
    ModelSetting[] Models, bool EnableTools = true)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string CredentialScope => Kind == "compatible" ? Endpoint ?? "" : Kind;
}

internal sealed class ProviderSettings
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string path;
    private readonly HttpClient http;
    private readonly ProviderCredentials credentials;
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private volatile ProviderSetting[] current;

    public ProviderSettings(IConfiguration config, IWebHostEnvironment environment, HttpClient http, ProviderCredentials credentials)
    {
        this.http = http;
        this.credentials = credentials;
        path = Path.GetFullPath(config["Agent:ProviderSettingsPath"] ?? "data/providers.json", environment.ContentRootPath);
        current = File.Exists(path)
            ? JsonSerializer.Deserialize<ProviderSetting[]>(File.ReadAllText(path), Json) ?? []
            : config.GetSection("Agent:Providers").GetChildren().Select(p => new ProviderSetting(
                p.Key, "compatible", p["Endpoint"],
                p.GetSection("Models").GetChildren().Select(m => new ModelSetting(m.Value!, "chat")).ToArray())).ToArray();
        current = ResolveProtocols(current);
    }

    private static ProviderSetting[] ResolveProtocols(ProviderSetting[] settings) => settings.Select(provider =>
        provider?.Models is { } models
            ? provider with { Models = models.Select(model => string.IsNullOrWhiteSpace(model?.Id)
                ? model! : ProviderDirectory.ResolveProtocols(provider.Kind, model)).ToArray() }
            : provider!).ToArray();

    public ProviderSetting[] Current => current;

    public (IModelProvider[] Providers, AgentModel[] Models) Build(ProviderSetting[] settings)
    {
        var providers = new List<IModelProvider> { new DemoProvider() };
        var models = new List<AgentModel> { new("demo", "demo", "本地演示") };
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "demo" };
        foreach (var setting in settings)
        {
            if (setting?.Id is not { Length: > 0 and <= 64 } id ||
                !Regex.IsMatch(id, @"\A[a-zA-Z0-9_-]+\z") || !ids.Add(id))
                throw new ArgumentException("提供商 ID 必须唯一，并且只能包含字母、数字、下划线和连字符。");

            if (setting.Models is null || setting.Models.Any(m => string.IsNullOrWhiteSpace(m?.Id) ||
                m.Id != m.Id.Trim() || m.Id.Any(char.IsControl)) ||
                setting.Models.Select(m => m.Id).Distinct(StringComparer.Ordinal).Count() != setting.Models.Length)
                throw new ArgumentException("模型 ID 必须非空且同一提供商内唯一。");

            var supported = ProviderDirectory.Protocols(setting.Kind);
            if (supported.Length == 0)
                throw new ArgumentException("提供商类型无效。");
            if (setting.Kind == "compatible" &&
                (!Uri.TryCreate(setting.Endpoint, UriKind.Absolute, out var endpoint) ||
                endpoint.Scheme is not ("https" or "http") || endpoint.UserInfo.Length != 0))
                throw new ArgumentException("兼容提供商需要有效的 Chat Completions HTTP(S) 地址。");

            if (setting.Models.Any(m => !supported.Contains(m.Protocol) ||
                (m.Protocols is { Length: > 0 } routes &&
                    (routes.Any(p => p is null || !supported.Contains(p.Id)) ||
                    routes.Select(p => p.Id).Distinct().Count() != routes.Length ||
                    !routes.Any(p => p.Id == m.Protocol) || (m.Enabled && !routes.Any(p => p.Streaming && (p.InputModalities is not { Length: > 0 } || p.InputModalities.Contains("text")))))) ||
                ((setting.Kind is "zen" or "opencode-go") && !Regex.IsMatch(m.Id, @"\A[A-Za-z0-9][A-Za-z0-9._-]*\z"))))
                throw new ArgumentException("模型默认协议或协议能力配置无效。");

            providers.Add(new ProtocolModelProvider(id, http, setting.Models.ToDictionary(m => m.Id,
                m => new ModelRoute(m.Protocol!, m.Protocols is { Length: > 0 } ? m.Protocols : null)),
                () => credentials.Get(id, setting.CredentialScope) ??
                    (setting.Kind == "compatible" ? null : throw new InvalidOperationException("Provider API key is not configured.")),
                (protocol, model) => ProviderDirectory.Inference(setting, protocol, model),
                setting.Kind is "zen" or "opencode-go", setting.EnableTools, null,
                setting.Kind == "openai" ? "max_completion_tokens" : "max_tokens"));

            models.AddRange(setting.Models.Where(m => m.Enabled).Select(m => new AgentModel($"{id}/{m.Id}", id, m.Id)));
        }
        return (providers.ToArray(), models.ToArray());
    }

    public Task<ModelSetting[]> DiscoverAsync(ProviderSetting provider, CancellationToken ct) =>
        ProviderDirectory.DiscoverAsync(provider, http, credentials.Get(provider.Id, provider.CredentialScope), ct);

    public bool HasCredential(ProviderSetting provider) => credentials.Has(provider.Id, provider.CredentialScope);

    public async Task<bool> SetCredentialAsync(string id, string? secret, CancellationToken ct)
    {
        await writeLock.WaitAsync(ct);
        try
        {
            var provider = current.FirstOrDefault(p => p.Id == id);
            if (provider is null) return false;
            if (secret is not null && provider.Kind == "compatible" &&
                !new Uri(provider.Endpoint!).IsLoopback && new Uri(provider.Endpoint!).Scheme != "https")
                throw new ArgumentException("带密钥的远程兼容端点需要 HTTPS。");
            credentials.Set(provider.Id, provider.CredentialScope, secret);
            return true;
        }
        finally { writeLock.Release(); }
    }

    public Task<ModelSetting[]> ProbeAsync(ProviderSetting draft, string? secret, bool clear, CancellationToken ct)
    {
        var provider = draft with { Models = [] };
        Build([provider]);
        secret = ValidateCredential(provider, secret, clear);
        if (!clear) secret ??= credentials.Get(provider.Id, provider.CredentialScope);
        if (secret is null && provider.Kind != "compatible") throw new ArgumentException("请填写 API 密钥。");
        return ProviderDirectory.DiscoverAsync(provider, http, secret, ct);
    }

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
            secret = ValidateCredential(updated, secret, clear);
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

    private AgentModelCatalog BuildCatalog(ProviderSetting[] settings)
    {
        var (providers, models) = Build(settings);
        return new AgentModelCatalog(providers, models);
    }

    private async Task PublishAsync(ProviderSetting[] settings, AgentModelCatalog catalog, AgentRuntime runtime, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(settings, Json), ct);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
        runtime.SetModelCatalog(catalog);
        current = settings;
    }

    private static string? ValidateCredential(ProviderSetting provider, string? secret, bool clear)
    {
        if (secret is null) return null;
        if (clear || string.IsNullOrWhiteSpace(secret) || secret.Length > 4096 || secret.Any(char.IsControl))
            throw new ArgumentException("API 密钥格式无效。");
        if (provider.Kind == "compatible")
        {
            var endpoint = new Uri(provider.Endpoint!);
            if (!endpoint.IsLoopback && endpoint.Scheme != "https")
                throw new ArgumentException("带密钥的远程兼容端点需要 HTTPS。");
        }
        return secret.Trim();
    }
}

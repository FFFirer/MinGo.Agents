using MinGo.Agents.Providers;
using Microsoft.Extensions.Options;
using MinGo.Agents.Harness;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using MinGo.Agents.Core;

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
    private readonly ConcurrentDictionary<ProviderSetting, Lazy<Task<ModelSetting[]>>> refreshes = new();
    private readonly ConcurrentDictionary<ProviderSetting, ModelRefresh> refreshStatus = new();
    private volatile Dictionary<string, ModelSnapshot> snapshots;

    public sealed record ModelRefresh(DateTimeOffset? LastSuccess, string? Error);
    private sealed record ModelSnapshot(string Scope, bool UseBaseAddress, string? ModelsEndpoint,
        DateTimeOffset RefreshedAt, ModelSetting[] Models);
    private sealed class RequestCredential(string? secret) : ICredentialResolver
    {
        public ValueTask<string?> ResolveAsync(CredentialRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(secret);
        }
    }

    private ModelSnapshot? Snapshot(ProviderSetting provider) =>
        provider.DiscoverModels && snapshots.GetValueOrDefault(provider.Id) is { } snapshot &&
        snapshot.Scope == provider.CredentialScope && snapshot.UseBaseAddress == provider.UseBaseAddress &&
        snapshot.ModelsEndpoint == provider.ModelsEndpoint ? snapshot : null;

    public ModelRefresh? RefreshStatus(ProviderSetting provider) => refreshStatus.GetValueOrDefault(provider) ??
        (Snapshot(provider) is { } snapshot ? new(snapshot.RefreshedAt, null) : null);

    public ModelSetting[] ViewModels(ProviderSetting provider)
    {
        if (Snapshot(provider) is not { } snapshot) return provider.Models.Select(model => ModelCapacityCatalog.Default.Apply(provider, model)).ToArray();
        var configured = provider.Models.ToDictionary(model => model.Id);
        var discovered = snapshot.Models.Select(remote =>
        {
            if (!configured.Remove(remote.Id, out var local)) return remote with { Enabled = false };
            if (local.Discovered == false ||
                (provider.Kind == ServerConstants.CompatibleProvider && remote.ProtocolSource != "provider" && local.Protocol != remote.Protocol))
            {
                var routes = local.Protocols?.Select(route =>
                {
                    var discoveredRoute = remote.Protocols?.FirstOrDefault(protocol => protocol.Id == route.Id);
                    return discoveredRoute?.ReasoningEfforts is null ? route : route with
                    {
                        ReasoningEfforts = discoveredRoute.ReasoningEfforts,
                        DefaultReasoningEffort = discoveredRoute.DefaultReasoningEffort
                    };
                }).ToArray();
                return local with { Protocols = routes };
            }
            var preferred = remote.Protocols!.Any(route => route.Id == local.Protocol) ? local.Protocol : remote.Protocol;
            return remote with { Protocol = preferred, Enabled = local.Enabled,
                ReasoningEffortOverride = local.ReasoningEffortOverride, ContextWindowOverride = local.ContextWindowOverride };
        });
        return discovered.Concat(configured.Values.Select(model => model with { Unavailable = model.Discovered == true }))
            .Select(model => ModelCapacityCatalog.Default.Apply(provider, model)).ToArray();
    }

    public ProviderSettings(IOptions<AgentOptions> options, IWebHostEnvironment environment, HttpClient http, ProviderCredentials credentials,
        SupplierRegistry suppliers, IReadOnlyDictionary<string, IModelProtocol> protocols)
    {
        this.http = http;
        this.credentials = credentials;
        this.suppliers = suppliers;
        this.protocols = protocols;
        path = Path.GetFullPath(options.Value.ProviderSettingsPath, environment.ContentRootPath);
        snapshotPath = path + ".models";
        try
        {
            snapshots = File.Exists(snapshotPath)
                ? JsonSerializer.Deserialize<Dictionary<string, ModelSnapshot>>(File.ReadAllText(snapshotPath), Json) ?? []
                : [];
        }
        catch (JsonException) { snapshots = []; }
        current = File.Exists(path)
            ? JsonSerializer.Deserialize<ProviderSetting[]>(File.ReadAllText(path), Json) ?? []
            : options.Value.Providers.Select(provider => new ProviderSetting(
                provider.Key, provider.Value.Kind, provider.Value.Endpoint,
                provider.Value.Models.Select(model => new ModelSetting(model, null)).ToArray())).ToArray();
        current = ResolveProtocols(current);
    }

    private ProviderSetting[] ResolveProtocols(ProviderSetting[] settings) => settings.Select(provider =>
        provider?.Models is { } models
            ? provider with { Models = models.Select(model => string.IsNullOrWhiteSpace(model?.Id)
                ? model! : ModelCapacityCatalog.Default.Apply(provider,
                    ProviderDirectory.ResolveProtocols(suppliers.Find(provider.Kind), model with { Unavailable = false }))).ToArray() }
            : provider!).ToArray();

    public ProviderSetting[] Current => current;

    public (ModelProviderRegistration[] Providers, AgentModel[] Models) Build(ProviderSetting[] settings)
    {
        var providers = new List<ModelProviderRegistration>();
        var models = new List<AgentModel>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var setting in settings)
        {
            if (setting?.Id is not { Length: > 0 and <= 64 } id ||
                !Regex.IsMatch(id, @"\A[a-zA-Z0-9_-]+\z") || !ids.Add(id))
                throw new ArgumentException("提供商 ID 必须唯一，并且只能包含字母、数字、下划线和连字符。");
            if (setting.Name is { } name && (name.Length > 120 || name.Any(char.IsControl)))
                throw new ArgumentException("提供商名称最多 120 字，且不能包含控制字符。");

            if (setting.Models is null || setting.Models.Any(m => string.IsNullOrWhiteSpace(m?.Id) ||
                m.Id != m.Id.Trim() || m.Id.Any(char.IsControl)) ||
                setting.Models.Select(m => m.Id).Distinct(StringComparer.Ordinal).Count() != setting.Models.Length)
                throw new ArgumentException("模型 ID 必须非空且同一提供商内唯一。");

            var supplier = suppliers.Find(setting.Kind);
            var supported = supplier?.Protocols(setting).Where(protocols.ContainsKey).ToArray() ?? [];
            if (supported.Length == 0)
                throw new ArgumentException("提供商类型无效。");
            if (setting.Authentication is { } authentication &&
                (setting.Kind != ServerConstants.CompatibleProvider || authentication is not ("auto" or "none" or "bearer" or "api-key")))
                throw new ArgumentException("提供商认证方式无效。");
            if ((setting.Kind == ServerConstants.CompatibleProvider || supplier is DashScopeSupplier && setting.Endpoint is not null) &&
                (!Uri.TryCreate(setting.Endpoint, UriKind.Absolute, out var endpoint) ||
                endpoint.Scheme is not ("https" or "http") || endpoint.UserInfo.Length != 0 ||
                ((setting.UseBaseAddress || supplier is DashScopeSupplier) && (endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0))))
                throw new ArgumentException("兼容提供商需要有效的 HTTP(S) 地址。基础地址不能包含查询或片段。");
            if (new[] { setting.ModelsEndpoint, setting.ChatEndpoint, setting.ResponsesEndpoint }.OfType<string>().Any(address =>
                (setting.Kind != ServerConstants.CompatibleProvider && supplier is not DashScopeSupplier) || !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
                uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
                uri.GetLeftPart(UriPartial.Authority) != new Uri(setting.Endpoint!).GetLeftPart(UriPartial.Authority)))
                throw new ArgumentException("自定义接口地址必须与 API 地址使用相同的协议、主机和端口。");
            if (supplier is DashScopeSupplier && (setting.ChatEndpoint is not null || setting.ResponsesEndpoint is not null ||
                setting.ModelsEndpoint is not null && setting.Endpoint is null)) throw new ArgumentException("DashScope 使用基础地址与同源模型清单地址。");
            if (!setting.UseBaseAddress && (setting.ChatEndpoint is not null || setting.ResponsesEndpoint is not null))
                throw new ArgumentException("单独配置推理接口前，请启用基础地址。");

            if (setting.Models.Any(m => !supported.Contains(m.Protocol) ||
                (m.Protocols is { Length: > 0 } routes &&
                    (routes.Any(p => p is null || !supported.Contains(p.Id)) ||
                    routes.Select(p => p.Id).Distinct().Count() != routes.Length ||
                    !routes.Any(p => p.Id == m.Protocol) || (m.Enabled && !routes.Any(p => p.Streaming && (p.InputModalities is not { Length: > 0 } || p.InputModalities.Contains("text")))))) ||
                ((setting.Kind is "zen" or "opencode-go") && !Regex.IsMatch(m.Id, @"\A[A-Za-z0-9][A-Za-z0-9._-]*\z"))))
                throw new ArgumentException("模型默认协议或协议能力配置无效。");

            if (setting.Models.Any(m => m.ContextWindowOverride is < 1024))
                throw new ArgumentException("最大上下文必须是至少 1024 的整数。");
            if (setting.Models.SelectMany(m => m.Protocols ?? []).Any(p =>
                p.ContextWindow is < 1024 || p.MaxInputTokens is <= 0 || p.MaxOutputTokens is <= 0))
                throw new ArgumentException("模型上下文、输入或输出上限无效。");
            var effective = ViewModels(setting).Select(model => ModelCapacityCatalog.Default.Apply(setting,
                ProviderDirectory.ResolveProtocols(supplier, model))).ToArray();
            providers.Add(new(id, ProviderDirectory.CreateAuthenticated(supplier!, setting with { Models = effective }, http, credentials, protocols: protocols)));

            models.AddRange(effective.Where(m => m.Enabled && !m.Unavailable &&
                (m.Protocols is not { Length: > 0 } ||
                 m.Protocols.Any(p => p.Streaming && (p.InputModalities is not { Length: > 0 } || p.InputModalities.Contains("text")))))
                .Select(m =>
                {
                    var routes = (m.Protocols ?? [])
                        .Where(p => p.Streaming && (p.InputModalities is not { Length: > 0 } || p.InputModalities.Contains("text")))
                        .ToArray();
                    var efforts = routes.Select(p => p.ReasoningEfforts ?? [])
                        .Aggregate((IEnumerable<string>?)null, (common, levels) => common is null ? levels : common.Intersect(levels))
                        ?.ToArray() ?? [];
                    var preferred = routes.FirstOrDefault(p => p.Id == m.Protocol) ?? routes.FirstOrDefault();
                    var defaultEffort = m.ReasoningEffortOverride is { } configuredEffort && efforts.Contains(configuredEffort)
                        ? configuredEffort : preferred?.DefaultReasoningEffort;
                    return new AgentModel($"{id}/{m.Id}", id, m.Id)
                    {
                        Protocols = routes.Select(p => new AgentModelProtocol(p.Id, p.ReasoningEfforts ?? [], p.DefaultReasoningEffort,
                            p.ContextWindow ?? m.ContextWindowOverride, p.MaxOutputTokens) { InputModalities = p.InputModalities ?? ["text"], MaxInputTokens = p.MaxInputTokens }).ToArray(),
                        ContextWindow = preferred?.ContextWindow ?? m.ContextWindowOverride,
                        MaxOutputTokens = preferred?.MaxOutputTokens,
                        ContextSource = preferred?.CatalogFields?.Contains("context_window") == true
                            ? $"catalog:{preferred.CapacitySource}@{preferred.CapacityCheckedOn}"
                            : (preferred?.ContextWindow ?? m.ContextWindowOverride) is null ? "application_default" : "model_configuration",
                        ReasoningEfforts = efforts,
                        DefaultReasoningEffort = defaultEffort is { } level && efforts.Contains(level)
                            ? level : null
                    };
                }));
        }
        return (providers.ToArray(), models.ToArray());
    }

    public Task<ModelSetting[]> DiscoverAsync(ProviderSetting provider, AgentRuntime runtime, CancellationToken ct) =>
        refreshes.GetOrAdd(provider, p => new Lazy<Task<ModelSetting[]>>(() => RefreshAsync(p, runtime))).Value.WaitAsync(ct);

    private async Task<ModelSetting[]> RefreshAsync(ProviderSetting provider, AgentRuntime runtime)
    {
        try
        {
            if (!provider.DiscoverModels) return [];
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var key = credentials.Get(provider.Id, provider.CredentialScope);
            var models = await ProviderDirectory.DiscoverAuthenticatedAsync(suppliers.Get(provider.Kind), provider, http,
                new RequestCredential(key), deadline.Token);
            await writeLock.WaitAsync(deadline.Token);
            try
            {
                var active = current.FirstOrDefault(p => p.Id == provider.Id);
                if (active is not null && active.DiscoverModels && active.Kind == provider.Kind &&
                    active.CredentialScope == provider.CredentialScope && active.UseBaseAddress == provider.UseBaseAddress &&
                    active.ModelsEndpoint == provider.ModelsEndpoint &&
                    key == credentials.Get(active.Id, active.CredentialScope))
                {
                    var refreshedAt = DateTimeOffset.UtcNow;
                    var next = new Dictionary<string, ModelSnapshot>(snapshots)
                    {
                        [active.Id] = new(active.CredentialScope, active.UseBaseAddress, active.ModelsEndpoint, refreshedAt, models)
                    };
                    await WriteJsonAsync(snapshotPath, next, deadline.Token);
                    snapshots = next;
                    runtime.SetModelCatalog(BuildCatalog(current));
                    refreshStatus[active] = new(refreshedAt, null);
                }
            }
            finally { writeLock.Release(); }
            return models;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException
            or IOException or ProviderAuthenticationException)
        {
            refreshStatus[provider] = new(RefreshStatus(provider)?.LastSuccess, "刷新模型失败。");
            throw;
        }
        finally
        {
            refreshes.TryRemove(provider, out _);
            if (!current.Contains(provider)) refreshStatus.TryRemove(provider, out _);
        }
    }

    public string? Address(ProviderSetting provider) => suppliers.Find(provider.Kind)?.Address(provider);

    public bool HasCredential(ProviderSetting provider) => credentials.Has(provider.Id, provider.CredentialScope);

    public async Task<bool> SetCredentialAsync(string id, string? secret, CancellationToken ct)
    {
        await writeLock.WaitAsync(ct);
        try
        {
            var provider = current.FirstOrDefault(p => p.Id == id);
            if (provider is null) return false;
            credentials.Set(provider.Id, provider.CredentialScope, ValidateCredential(provider, secret, clear: false));
            return true;
        }
        finally { writeLock.Release(); }
    }

    public Task<ModelSetting[]> ProbeAsync(ProviderSetting draft, string? secret, bool clear, CancellationToken ct)
    {
        var provider = draft with { Models = [] };
        Build([provider]);
        return ProviderDirectory.DiscoverAuthenticatedAsync(suppliers.Get(provider.Kind), provider, http, ProbeCredential(provider, secret, clear), ct);
    }

    public async Task ProbeInferenceAsync(ProviderSetting draft, ModelSetting model, string? secret, bool clear, CancellationToken ct)
    {
        var settings = ResolveProtocols([draft with { Models = [model], EnableTools = false }]);
        var provider = settings[0];
        Build(settings);
        var resolver = ProbeCredential(provider, secret, clear);
        var client = ProviderDirectory.CreateAuthenticated(suppliers.Get(provider.Kind), provider, http, resolver, maxOutputTokens: 32, protocols: protocols);
        var (_, bound) = client.BindRoute(model.Id, null, preferTools: false);
        AgentMessage response;
        try
        {
            response = await bound.CompleteAsync(new(Guid.NewGuid(), null, [new("user", "Reply with OK.")], []), null, ct);
        }
        catch (InvalidOperationException error) when (error is not ProviderAuthenticationException)
        {
            throw new HttpRequestException("The provider did not complete its response.", error);
        }
        if (string.IsNullOrEmpty(response.Text))
            throw new HttpRequestException("The provider returned no text.");
    }

    private ICredentialResolver ProbeCredential(ProviderSetting provider, string? secret, bool clear)
    {
        secret = ValidateCredential(provider, secret, clear);
        return secret is not null || clear ? new RequestCredential(secret) : credentials;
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
        await WriteJsonAsync(path, settings, ct);
        runtime.SetModelCatalog(catalog);
        current = settings;
        foreach (var provider in refreshStatus.Keys)
            if (!settings.Contains(provider)) refreshStatus.TryRemove(provider, out _);
    }

    private static async Task WriteJsonAsync<T>(string destination, T value, CancellationToken ct)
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

    private static string? ValidateCredential(ProviderSetting provider, string? secret, bool clear)
    {
        if (secret is null) return null;
        if (provider.Kind == ServerConstants.CompatibleProvider && provider.Authentication == "none")
            throw new ArgumentException("匿名连接无需 API 密钥。");
        if (clear || string.IsNullOrWhiteSpace(secret) || secret.Length > 4096 || secret.Any(char.IsControl))
            throw new ArgumentException("API 密钥格式无效。");
        if (provider.Kind == ServerConstants.CompatibleProvider)
        {
            var endpoint = new Uri(provider.Endpoint!);
            if (!endpoint.IsLoopback && endpoint.Scheme != "https")
                throw new ArgumentException("带密钥的远程兼容端点需要 HTTPS。");
        }
        return secret.Trim();
    }
}

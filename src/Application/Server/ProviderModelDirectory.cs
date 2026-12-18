using System.Collections.Concurrent;
using System.Text.Json;
using MinGo.Agents.Harness;
using MinGo.Agents.Providers;

/// <summary>Discovered model snapshots, refresh status and discovery requests.</summary>
internal sealed class ProviderModelDirectory(ProviderSettings settings)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly ConcurrentDictionary<ProviderSetting, Lazy<Task<ModelSetting[]>>> refreshes = new();
    private readonly ConcurrentDictionary<ProviderSetting, ProviderSettings.ModelRefresh> refreshStatus = new();
    private volatile Dictionary<string, ModelSnapshot> snapshots = [];
    private sealed record ModelSnapshot(string Scope, bool UseBaseAddress, string? ModelsEndpoint,
        DateTimeOffset RefreshedAt, ModelSetting[] Models);

    public void Load(string snapshotPath)
    {
        try
        {
            snapshots = File.Exists(snapshotPath)
                ? JsonSerializer.Deserialize<Dictionary<string, ModelSnapshot>>(File.ReadAllText(snapshotPath), Json) ?? []
                : [];
        }
        catch (JsonException) { snapshots = []; }
    }

    private ModelSnapshot? Snapshot(ProviderSetting provider) =>
        provider.DiscoverModels && snapshots.GetValueOrDefault(provider.Id) is { } snapshot &&
        snapshot.Scope == provider.CredentialScope && snapshot.UseBaseAddress == provider.UseBaseAddress &&
        snapshot.ModelsEndpoint == provider.ModelsEndpoint ? snapshot : null;

    public ProviderSettings.ModelRefresh? RefreshStatus(ProviderSetting provider) => refreshStatus.GetValueOrDefault(provider) ??
        (Snapshot(provider) is { } snapshot ? new(snapshot.RefreshedAt, null) : null);

    public ModelSetting[] ViewModels(ProviderSetting provider)
    {
        var supplier = settings.Suppliers.Find(provider.Kind);
        if (Snapshot(provider) is not { } snapshot) return provider.Models.Select(model => ModelCapacityCatalog.Default.Apply(supplier, provider, model)).ToArray();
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
            .Select(model => ModelCapacityCatalog.Default.Apply(supplier, provider, model)).ToArray();
    }

    public Task<ModelSetting[]> DiscoverAsync(ProviderSetting provider, AgentRuntime runtime, CancellationToken ct) =>
        refreshes.GetOrAdd(provider, p => new Lazy<Task<ModelSetting[]>>(() => RefreshAsync(p, runtime))).Value.WaitAsync(ct);

    private async Task<ModelSetting[]> RefreshAsync(ProviderSetting provider, AgentRuntime runtime)
    {
        try
        {
            if (!provider.DiscoverModels) return [];
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var key = settings.Credentials.Get(provider.Id, provider.CredentialScope);
            var models = await ProviderDirectory.DiscoverAuthenticatedAsync(settings.Suppliers.Get(provider.Kind), provider, settings.Http,
                new RequestCredential(key), deadline.Token);
            await settings.WriteLock.WaitAsync(deadline.Token);
            try
            {
                var active = settings.Current.FirstOrDefault(p => p.Id == provider.Id);
                if (active is not null && active.DiscoverModels && active.Kind == provider.Kind &&
                    active.CredentialScope == provider.CredentialScope && active.UseBaseAddress == provider.UseBaseAddress &&
                    active.ModelsEndpoint == provider.ModelsEndpoint &&
                    key == settings.Credentials.Get(active.Id, active.CredentialScope))
                {
                    var refreshedAt = DateTimeOffset.UtcNow;
                    var next = new Dictionary<string, ModelSnapshot>(snapshots)
                    {
                        [active.Id] = new(active.CredentialScope, active.UseBaseAddress, active.ModelsEndpoint, refreshedAt, models)
                    };
                    await ProviderSettings.WriteJsonAsync(settings.SnapshotPath, next, deadline.Token);
                    snapshots = next;
                    runtime.SetModelCatalog(settings.BuildCatalog(settings.Current));
                    refreshStatus[active] = new(refreshedAt, null);
                }
            }
            finally { settings.WriteLock.Release(); }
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
            if (!settings.Current.Contains(provider)) refreshStatus.TryRemove(provider, out _);
        }
    }

    public void Prune(ProviderSetting[] current)
    {
        foreach (var provider in refreshStatus.Keys)
            if (!current.Contains(provider)) refreshStatus.TryRemove(provider, out _);
    }
}

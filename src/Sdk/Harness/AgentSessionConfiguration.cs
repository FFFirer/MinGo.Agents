using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

/// <summary>Idle-session configuration: model, context budget, auto compression and workspace binding.</summary>
internal sealed class AgentSessionConfiguration(AgentRuntime runtime)
{
    public Task<AgentSession?> ConfigureContextAsync(Guid id, ModelContextLimits? limits, CancellationToken ct = default)
        => ConfigureContextCoreAsync(id, limits, false, ct);

    /// <summary>Select a session window; the SDK chooses an output allowance independently of model output capability.</summary>
    public Task<AgentSession?> ConfigureContextWindowAsync(Guid id, int windowTokens, CancellationToken ct = default)
        => ConfigureContextCoreAsync(id, new(windowTokens, 1), true, ct);

    private Task<AgentSession?> ConfigureContextCoreAsync(Guid id, ModelContextLimits? limits, bool defaultOutput, CancellationToken ct) =>
        runtime.MutateSessionAsync(id, null, session =>
        {
            if (session.Plan.Profile?.ContextTokens is { } cap && (limits is null || limits.WindowTokens > cap ||
                session.Plan.Profile.OutputTokens is { } outputCap && limits.ReservedOutputTokens > outputCap && !defaultOutput))
                throw new ArgumentException("Context configuration exceeds the saved profile budget.");
            if (limits is not null)
            {
                var catalog = runtime.ForPlan(session.Plan).Registrations.Catalog;
                if (!catalog.Models.TryGetValue(session.ModelId, out var model))
                    throw new ArgumentException("The session model is unavailable.");
                var registration = catalog.Providers[model.Provider];
                var provider = registration.Resolver is { } resolver
                    ? resolver.BindRoute(model.Name, session.Route, session.Plan.ToolNames.Count > 0).Provider
                    : registration.Provider;
                var maximum = provider?.ContextLimits ?? ModelContextLimits.Default;
                if (defaultOutput) limits = limits with { ReservedOutputTokens = Math.Min(session.Plan.Profile?.OutputTokens ?? int.MaxValue,
                    Math.Min(maximum.ReservedOutputTokens, Math.Max(1, limits.WindowTokens / 4))) };
                if (limits.WindowTokens < 1024 || limits.WindowTokens > maximum.WindowTokens ||
                    limits.ReservedOutputTokens < 1 || limits.ReservedOutputTokens >= limits.WindowTokens ||
                    limits.ReservedOutputTokens > (maximum.MaxOutputTokens ?? maximum.ReservedOutputTokens))
                    throw new ArgumentException("Context budget exceeds the configured model limits.");
                var resolved = ModelContextLimits.Resolve(limits, maximum);
                if (new ContextBudget(0, resolved.WindowTokens, resolved.ReservedOutputTokens)
                    { MaxInputTokens = resolved.MaxInputTokens, SafetyMarginTokens = resolved.SafetyMarginTokens }.InputLimit <= 0)
                    throw new ArgumentException("Context budget must leave room for input and safety margin.");
            }
            return session with { ContextLimits = limits, UpdatedAt = DateTimeOffset.UtcNow };
        }, ct);

    public Task<AgentSession?> ConfigureModelAsync(Guid id, string modelId, string? reasoningEffort, CancellationToken ct = default)
        => ConfigureModelAsync(id, modelId, reasoningEffort, null, ct);

    public Task<AgentSession?> ConfigureModelAsync(Guid id, string modelId, string? reasoningEffort, string? protocol, CancellationToken ct = default)
        => ConfigureModelCoreAsync(id, modelId, reasoningEffort, protocol, null, ct);

    public Task<AgentSession?> ConfigureModelAsync(Guid id, string modelId, string? reasoningEffort, string? protocol,
        long expectedRevision, CancellationToken ct = default)
        => ConfigureModelCoreAsync(id, modelId, reasoningEffort, protocol, expectedRevision, ct);

    private Task<AgentSession?> ConfigureModelCoreAsync(Guid id, string modelId, string? reasoningEffort, string? protocol,
        long? expectedRevision, CancellationToken ct) =>
        runtime.MutateSessionAsync(id, expectedRevision, session =>
        {
            AgentRuntime.CheckProfileModel(session.Plan, modelId);
            var catalog = runtime.ForPlan(session.Plan).Registrations.Catalog;
            if (!catalog.Models.TryGetValue(modelId, out var model))
                throw new ArgumentException("Unknown model.");
            var preferences = session.ModelPreferences.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
            var currentRoute = session.Route;
            if (currentRoute is null && catalog.Models.TryGetValue(session.ModelId, out var currentModel))
                currentRoute = catalog.Providers[currentModel.Provider].Resolver?
                    .SelectRoute(currentModel.Name, null, session.Plan.ToolNames.Count > 0)?.Binding;
            preferences[session.ModelId] = new(session.ReasoningEffort, session.ContextLimits, currentRoute);
            static string Key(string model, string? route) => System.Text.Json.JsonSerializer.Serialize(new[] { model, route ?? "" });
            preferences[Key(session.ModelId, currentRoute?.Protocol)] = preferences[session.ModelId];
            preferences.TryGetValue(modelId, out var saved);
            var registration = catalog.Providers[model.Provider];
            (ModelRouteBinding Binding, IModelProvider Provider)? bound = null;
            if (registration.Resolver is null)
            {
                if (protocol is not null) throw new ArgumentException("Protocol selection is unsupported.");
            }
            else
            {
                var requested = protocol ?? saved?.Route?.Protocol;
                bound = registration.Resolver.SelectRoute(model.Name, requested, session.Plan.ToolNames.Count > 0);
                if (bound is null && requested is not null)
                    throw new ArgumentException("Protocol selection is unsupported.");
            }
            if (!preferences.TryGetValue(Key(modelId, bound?.Binding.Protocol), out var matching))
                matching = saved?.Route?.Protocol == bound?.Binding.Protocol ? saved : null;
            saved = matching;
            var profile = model.Protocols.FirstOrDefault(p => p.Id == bound?.Binding.Protocol);
            var effort = reasoningEffort ?? saved?.ReasoningEffort ?? profile?.DefaultReasoningEffort ?? model.DefaultReasoningEffort;
            if (effort is not null && !(profile?.ReasoningEfforts ?? model.ReasoningEfforts).Contains(effort))
                throw new ArgumentException("Unsupported reasoning effort.");
            var maximum = bound?.Provider.ContextLimits ?? registration.Provider?.ContextLimits ?? ModelContextLimits.Default;
            var limits = saved?.ContextLimits;
            if (session.Plan.Profile is { ContextTokens: { } cap } binding)
            {
                limits ??= new(cap, binding.OutputTokens ?? Math.Min(maximum.ReservedOutputTokens, Math.Max(1, cap / 4)));
                if (limits.WindowTokens > cap || binding.OutputTokens is { } outputCap && limits.ReservedOutputTokens > outputCap)
                    throw new ArgumentException("Saved model preference exceeds profile budget.");
            }
            if (limits is not null && (limits.WindowTokens > maximum.WindowTokens || limits.ReservedOutputTokens > (maximum.MaxOutputTokens ?? maximum.ReservedOutputTokens)))
                throw new ArgumentException("Saved context budget exceeds model limits.");
            return session with {
                ModelId = modelId, ReasoningEffort = effort, ContextLimits = limits,
                Route = bound?.Binding, ModelPreferences = preferences, UpdatedAt = DateTimeOffset.UtcNow
            };
        }, ct);

    public Task<AgentSession?> ConfigureAutoContextAsync(Guid id, bool enabled, CancellationToken ct = default) =>
        runtime.MutateSessionAsync(id, null, session => session.AutoCompressContext == enabled ? session :
            session with { AutoCompressContext = enabled, UpdatedAt = DateTimeOffset.UtcNow }, ct);

    public Task<AgentSession?> ConfigureWorkspaceAsync(Guid id, Guid? workspaceId, long expectedRevision, CancellationToken ct = default)
    {
        if (expectedRevision < 0 || workspaceId == Guid.Empty) throw new ArgumentException("Invalid workspace or session revision.");
        return runtime.MutateSessionAsync(id, expectedRevision, session =>
        {
            var effective = runtime.ForPlan(session.Plan);
            if (workspaceId is { } selected && !(effective.Options.WorkspaceAvailable?.Invoke(selected)
                ?? (effective.Options.WorkspaceTools?.Invoke(selected).Count > 0)))
                throw new ArgumentException("The selected workspace is unavailable.");
            if (session.WorkspaceId == workspaceId) return session;
            return session with { WorkspaceId = workspaceId, UpdatedAt = DateTimeOffset.UtcNow };
        }, ct);
    }
}

using MinGo.Agents.Core;
using static MinGo.Agents.Harness.RunRecovery;

namespace MinGo.Agents.Harness;

public sealed partial class AgentRuntime
{
    private readonly ISessionStore store;
    private readonly RuntimeRegistrations registrations;
    private readonly SessionOperations operations = new();
    private readonly HarnessOptions options;

    public AgentRuntime(ISessionStore store, IEnumerable<ModelProviderRegistration> providers,
        IEnumerable<AgentModel> models, IEnumerable<AgentTool>? tools = null,
        IEnumerable<HarnessDefinition>? harnesses = null, HarnessOptions? options = null)
    {
        this.store = store;
        this.options = options ?? new();
        registrations = new(providers, models, tools ?? [AgentTool.UtcTime], harnesses ?? []);
    }

    internal HarnessPipeline Pipeline { get; init; } = new([], [], []);
    public void SetModelCatalog(AgentModelCatalog next) => registrations.Catalog = next;
    public bool TrySteer(Guid sessionId, Guid runId, string text) => operations.TrySteer(sessionId, runId, text);

    public AgentModel[] Models => registrations.Catalog.Models.Values.ToArray();

    public AgentToolDefinition[] ListTools() => registrations.Tools.Values.Concat(options.GeneralTools?.Invoke() ?? []).Select(tool => tool.Definition)
        .OrderBy(tool => tool.Name, StringComparer.Ordinal).ToArray();

    public void SetTools(IEnumerable<AgentTool> tools) =>
        registrations.Tools = RuntimeRegistrations.FreezeTools(tools);

    public HarnessDefinition[] ListHarnesses() => registrations.Plans.Values.ToArray();

    public bool IsRunning(Guid id) => operations.IsRunning(id);

    public Task<AgentSession[]> ListAsync(CancellationToken ct = default) => store.ListAsync(ct);
    public async Task<AgentSession?> GetAsync(Guid id, CancellationToken ct = default)
    {
        var session = await store.GetAsync(id, ct);
        return session is not null && !IsRunning(id)
            ? session with { Runs = session.Runs.Select(RecoverInterrupted).ToArray() } : session;
    }

    public async Task<AgentSession> CreateAsync(string modelId, string? title, string harnessId, Guid? workspaceId = null,
        string? reasoningEffort = null, CancellationToken ct = default)
    {
        if (!registrations.Catalog.Models.TryGetValue(modelId, out var model))
            throw new ArgumentException("Unknown model.");
        if (reasoningEffort is not null && !model.ReasoningEfforts.Contains(reasoningEffort))
            throw new ArgumentException("Unsupported model reasoning effort.", nameof(reasoningEffort));
        if (string.IsNullOrWhiteSpace(harnessId) || !registrations.Plans.TryGetValue(harnessId, out var plan))
            throw new ArgumentException("Unknown harness.", nameof(harnessId));

        var session = new AgentSession(Guid.NewGuid(), string.IsNullOrWhiteSpace(title) ? "新会话" : title.Trim(),
            modelId, DateTimeOffset.UtcNow, []) { HarnessId = harnessId, Plan = plan, WorkspaceId = workspaceId,
                ReasoningEffort = reasoningEffort ?? model.DefaultReasoningEffort };
        return await store.CommitAsync(session, null, ct);
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        using var operation = operations.Enter(id);
        return await store.DeleteAsync(id, ct);
    }

    public Task<AgentSession?> ConfigureContextAsync(Guid id, ModelContextLimits? limits, CancellationToken ct = default)
        => ConfigureContextCoreAsync(id, limits, false, ct);

    /// <summary>Select a session window; the SDK chooses an output allowance independently of model output capability.</summary>
    public Task<AgentSession?> ConfigureContextWindowAsync(Guid id, int windowTokens, CancellationToken ct = default)
        => ConfigureContextCoreAsync(id, new(windowTokens, 1), true, ct);

    private async Task<AgentSession?> ConfigureContextCoreAsync(Guid id, ModelContextLimits? limits, bool defaultOutput, CancellationToken ct)
    {
        using var operation = operations.Enter(id);
        var session = await store.GetAsync(id, ct);
        if (session is null) return null;
        if (session.Runs.Any(run => RecoverInterrupted(run).Status is "paused" or "waiting_for_human"))
            throw new SessionBusyException();
        if (limits is not null)
        {
            if (!registrations.Catalog.Models.TryGetValue(session.ModelId, out var model))
                throw new ArgumentException("The session model is unavailable.");
            var registration = registrations.Catalog.Providers[model.Provider];
            var provider = registration.Resolver is { } resolver
                ? resolver.BindRoute(model.Name, session.Route, session.Plan.ToolNames.Count > 0).Provider
                : registration.Provider;
            var maximum = provider?.ContextLimits ?? ModelContextLimits.Default;
            if (defaultOutput) limits = limits with { ReservedOutputTokens = Math.Min(maximum.ReservedOutputTokens, Math.Max(1, limits.WindowTokens / 4)) };
            if (limits.WindowTokens < 1024 || limits.WindowTokens > maximum.WindowTokens ||
                limits.ReservedOutputTokens < 1 || limits.ReservedOutputTokens >= limits.WindowTokens ||
                limits.ReservedOutputTokens > (maximum.MaxOutputTokens ?? maximum.ReservedOutputTokens))
                throw new ArgumentException("Context budget exceeds the configured model limits.");
            var resolved = ModelContextLimits.Resolve(limits, maximum);
            if (new ContextBudget(0, resolved.WindowTokens, resolved.ReservedOutputTokens)
                { MaxInputTokens = resolved.MaxInputTokens, SafetyMarginTokens = resolved.SafetyMarginTokens }.InputLimit <= 0)
                throw new ArgumentException("Context budget must leave room for input and safety margin.");
        }
        return await store.CommitAsync(session with { ContextLimits = limits, UpdatedAt = DateTimeOffset.UtcNow }, session.Revision, ct);
    }

    public async Task<AgentSession?> ConfigureModelAsync(Guid id, string modelId, string? reasoningEffort, CancellationToken ct = default)
        => await ConfigureModelAsync(id, modelId, reasoningEffort, null, ct);

    public async Task<AgentSession?> ConfigureModelAsync(Guid id, string modelId, string? reasoningEffort, string? protocol, CancellationToken ct = default)
    {
        using var operation = operations.Enter(id);
        var session = await store.GetAsync(id, ct);
        if (session is null) return null;
        if (session.Runs.Any(run => RecoverInterrupted(run).Status is "paused" or "waiting_for_human"))
            throw new SessionBusyException();
        if (!registrations.Catalog.Models.TryGetValue(modelId, out var model))
            throw new ArgumentException("Unknown model.");
        var preferences = session.ModelPreferences.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        var currentRoute = session.Route;
        if (currentRoute is null && registrations.Catalog.Models.TryGetValue(session.ModelId, out var currentModel))
            currentRoute = registrations.Catalog.Providers[currentModel.Provider].Resolver?
                .SelectRoute(currentModel.Name, null, session.Plan.ToolNames.Count > 0).Binding;
        preferences[session.ModelId] = new(session.ReasoningEffort, session.ContextLimits, currentRoute);
        static string Key(string model, string? route) => System.Text.Json.JsonSerializer.Serialize(new[] { model, route ?? "" });
        preferences[Key(session.ModelId, currentRoute?.Protocol)] = preferences[session.ModelId];
        preferences.TryGetValue(modelId, out var saved);
        var registration = registrations.Catalog.Providers[model.Provider];
        if (registration.Resolver is null && protocol is not null) throw new ArgumentException("Protocol selection is unsupported.");
        var bound = registration.Resolver?.SelectRoute(model.Name, protocol ?? saved?.Route?.Protocol, session.Plan.ToolNames.Count > 0);
        if (!preferences.TryGetValue(Key(modelId, bound?.Binding.Protocol), out var matching))
            matching = saved?.Route?.Protocol == bound?.Binding.Protocol ? saved : null;
        saved = matching;
        var profile = model.Protocols.FirstOrDefault(p => p.Id == bound?.Binding.Protocol);
        var effort = reasoningEffort ?? saved?.ReasoningEffort ?? profile?.DefaultReasoningEffort ?? model.DefaultReasoningEffort;
        if (effort is not null && !(profile?.ReasoningEfforts ?? model.ReasoningEfforts).Contains(effort))
            throw new ArgumentException("Unsupported reasoning effort.");
        var maximum = bound?.Provider.ContextLimits ?? registration.Provider?.ContextLimits ?? ModelContextLimits.Default;
        var limits = saved?.ContextLimits;
        if (limits is not null && (limits.WindowTokens > maximum.WindowTokens || limits.ReservedOutputTokens > (maximum.MaxOutputTokens ?? maximum.ReservedOutputTokens)))
            throw new ArgumentException("Saved context budget exceeds model limits.");
        return await store.CommitAsync(session with {
            ModelId = modelId, ReasoningEffort = effort, ContextLimits = limits,
            Route = bound?.Binding, ModelPreferences = preferences, UpdatedAt = DateTimeOffset.UtcNow
        }, session.Revision, ct);
    }

    public async Task<AgentSession?> RenameAsync(Guid id, string title, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        using var operation = operations.Enter(id);
        var session = await store.GetAsync(id, ct);
        if (session is null) return null;
        session = session with { Title = title.Trim(), UpdatedAt = DateTimeOffset.UtcNow };
        return await store.CommitAsync(session, session.Revision, ct);
    }

    public IAsyncEnumerable<AgentEvent> RunAsync(Guid id, string prompt, CancellationToken ct = default) =>
        RunAsync(id, prompt, null, ct);

    public IAsyncEnumerable<AgentEvent> RunAsync(Guid id, string prompt, string? taskId,
        CancellationToken ct = default) => Execute(new(id, null, prompt) { TaskId = taskId }, ct);

    public IAsyncEnumerable<AgentEvent> DecideAsync(Guid id, Guid runId, ApprovalDecision decision,
        CancellationToken ct = default) => Execute(new(id, runId, null) { Decision = decision }, ct);

    public IAsyncEnumerable<AgentEvent> ContinueAsync(Guid id, Guid runId, int revision,
        CancellationToken ct = default) => ContinueAsync(new RunResumeInput(id, runId, revision), ct);

    public IAsyncEnumerable<AgentEvent> ContinueAsync(RunResumeInput input, CancellationToken ct = default) =>
        Execute(new(input.SessionId, input.RunId, null) { Revision = input.Revision }, ct);

    internal IAsyncEnumerable<AgentEvent> InvokeAsync(Guid sessionId, Guid invocationId, string? prompt,
        Guid? runId, int? revision, CancellationToken ct) =>
        Execute(new(sessionId, runId, prompt) { Revision = revision, InvocationId = invocationId }, ct);

    private IAsyncEnumerable<AgentEvent> Execute(HarnessRunRequest request, CancellationToken ct) =>
        Pipeline.Run(request, token => new RunExecution(store, registrations, operations, options, Pipeline)
            .ExecuteAsync(request, token), ct);

    public IAsyncEnumerable<AgentEvent> RunWithAttachmentsAsync(Guid id, string prompt, IReadOnlyList<AgentAttachment> attachments,
        string? taskId = null, CancellationToken ct = default) => Execute(new(id, null, prompt) { Attachments = attachments.ToArray(), TaskId = taskId }, ct);

    public async Task ValidateAttachmentsAsync(Guid id, IReadOnlyList<AgentAttachment> attachments, CancellationToken ct)
    {
        var session = await store.GetAsync(id, ct) ?? throw new KeyNotFoundException();
        var model = registrations.Catalog.Models[session.ModelId];
        var registration = registrations.Catalog.Providers[model.Provider];
        var tools = registrations.ResolveTools(session, HarnessPlan.Compile(session.Plan), options);
        var provider = registration.Resolver?.BindRoute(model.Name, session.Route, tools.Count > 0).Provider ?? registration.Provider!;
        AgentAttachment.Validate(attachments, provider.InputModalities);
        foreach (var message in session.Messages) AgentAttachment.Validate(message.Attachments, provider.InputModalities);
    }

}

public sealed class SessionBusyException() : Exception("This session already has an active operation.");
public sealed class ApprovalConflictException : Exception;

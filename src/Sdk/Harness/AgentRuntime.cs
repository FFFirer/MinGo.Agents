using MinGo.Agents.Core;
using static MinGo.Agents.Harness.RunRecovery;

namespace MinGo.Agents.Harness;

public sealed partial class AgentRuntime
{
    private readonly ISessionStore store;
    private readonly RuntimeRegistrations registrations;
    private readonly SessionOperations operations = new();
    private readonly HarnessOptions options;
    private readonly SemaphoreSlim ledgerInitialization = new(1);
    private bool ledgerInitialized;
    public IModelCallStore ModelCalls => options.ModelCalls!;

    public async Task InitializeModelCallsAsync(CancellationToken ct = default)
    {
        await ledgerInitialization.WaitAsync(ct);
        try
        {
            if (ledgerInitialized) return;
            await ModelCallLedger.ImportAsync(ModelCalls, await store.ListAsync(ct), ct);
            await ModelCallLedger.RecoverAsync(ModelCalls, ct);
            ledgerInitialized = true;
        }
        finally { ledgerInitialization.Release(); }
    }

    public async Task<ModelCallEntry[]> ReadModelCallsAsync(Guid? sessionId = null, CancellationToken ct = default)
    {
        await InitializeModelCallsAsync(ct);
        var snapshots = ModelCallLedger.FromSnapshots(sessionId is { } id
            ? await store.GetAsync(id, ct) is { } session ? [session] : [] : await store.ListAsync(ct));
        var entries = await ModelCalls.ListAsync(sessionId, ct);
        return entries.Concat(snapshots).DistinctBy(entry => entry.Call.Id).ToArray();
    }

    public AgentRuntime(ISessionStore store, IEnumerable<ModelProviderRegistration> providers,
        IEnumerable<AgentModel> models, IEnumerable<AgentTool>? tools = null,
        IEnumerable<HarnessDefinition>? harnesses = null, HarnessOptions? options = null)
    {
        this.store = store;
        this.options = (options ?? new()) with { ModelCalls = options?.ModelCalls ?? new InMemoryModelCallStore(),
            CallbackIdentityAliases = HarnessCallbackIdentity.Freeze(options?.CallbackIdentityAliases) };
        registrations = new(providers, models, tools ?? [AgentTool.UtcTime], harnesses ?? []);
    }

    internal HarnessComposition Composition { get; init; } = HarnessComposition.Empty;
    public void SetModelCatalog(AgentModelCatalog next)
    {
        registrations.Catalog = next;
        foreach (var runtime in profileRuntimes.Values) runtime.registrations.Catalog = next;
    }
    public bool TrySteer(Guid sessionId, Guid runId, string text) => operations.TrySteer(sessionId, runId, text);

    public AgentModel[] Models => registrations.Catalog.Models.Values.ToArray();

    public AgentToolDefinition[] ListTools() => registrations.Tools.Values.Concat(profileRuntimes.Values.SelectMany(runtime => runtime.registrations.Tools.Values))
        .Concat(options.GeneralTools?.Invoke() ?? []).DistinctBy(tool => tool.Definition.Name).Select(tool => tool.Definition)
        .OrderBy(tool => tool.Name, StringComparer.Ordinal).ToArray();

    public void SetTools(IEnumerable<AgentTool> tools)
    {
        var next = RuntimeRegistrations.FreezeTools(tools);
        foreach (var runtime in profileRuntimes.Values)
            runtime.registrations.Tools = RuntimeRegistrations.FreezeTools(next.Values.Concat(runtime.registrations.Tools.Values
                .Where(tool => !registrations.Tools.ContainsKey(tool.Definition.Name))));
        registrations.Tools = next;
    }

    public HarnessDefinition[] ListHarnesses() => registrations.Plans.Values.ToArray();

    public bool IsRunning(Guid id) => operations.IsRunning(id);

    /// <summary>Opaque identity of the effective execution configuration; resolves default routes without executing a model/tool.</summary>
    public async Task<string?> GetExecutionIdentityAsync(Guid id, CancellationToken ct = default)
    {
        var session = await store.GetAsync(id, ct);
        if (session is null) return null;
        if (session.Remote is not null) return HarnessComposition.Hash(new { session.Remote, session.Plan });
        var effective = ForPlan(session.Plan);
        if (!effective.registrations.Catalog.Models.TryGetValue(session.ModelId, out var model)) throw new InvalidOperationException("Session model unavailable.");
        var registration = effective.registrations.Catalog.Providers[model.Provider];
        var tools = effective.registrations.ResolveTools(session, HarnessPlan.Compile(session.Plan), effective.options);
        var route = registration.Resolver?.BindRoute(model.Name, session.Route, tools.Count > 0).Binding;
        return HarnessComposition.Hash(new
        {
            Schema = 1, session.Plan, Model = model, ProviderRevision = registration.Revision, Route = route,
            session.ContextLimits, session.ReasoningEffort, session.WorkspaceId,
            WorkspaceIdentity = session.WorkspaceId is { } workspace ? effective.options.WorkspaceIdentity?.Invoke(workspace) : null,
            Pipeline = effective.Composition.Identity, effective.options.CompositionVersion,
            Tools = tools.OrderBy(item => item.Key, StringComparer.Ordinal).Select(item => new { item.Key, item.Value.Revision, item.Value.Definition }).ToArray()
        });
    }

    public async Task<AgentSession[]> ListAsync(CancellationToken ct = default) =>
        (await store.ListAsync(ct)).Select(session => IsRunning(session.Id) ? session : session with
            { Runs = session.Runs.Select(RecoverInterrupted).ToArray() }).ToArray();
    public async Task<AgentSession?> GetAsync(Guid id, CancellationToken ct = default)
    {
        var session = await store.GetAsync(id, ct);
        return session is not null && !IsRunning(id)
            ? session with { Runs = session.Runs.Select(RecoverInterrupted).ToArray() } : session;
    }

    public async Task<AgentSession> CreateAsync(string modelId, string? title, string harnessId, Guid? workspaceId = null,
        string? reasoningEffort = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(harnessId) || !registrations.Plans.TryGetValue(harnessId, out var plan))
            throw new ArgumentException("Unknown harness.", nameof(harnessId));
        var effective = ForPlan(plan);
        if (string.IsNullOrWhiteSpace(modelId)) modelId = plan.Profile?.DefaultModel ?? modelId;
        CheckProfileModel(plan, modelId);
        if (!registrations.Catalog.Models.TryGetValue(modelId, out var model))
            throw new ArgumentException("Unknown model.");
        if (reasoningEffort is not null && !model.ReasoningEfforts.Contains(reasoningEffort))
            throw new ArgumentException("Unsupported model reasoning effort.", nameof(reasoningEffort));
        var session = new AgentSession(Guid.NewGuid(), string.IsNullOrWhiteSpace(title) ? "新会话" : title.Trim(),
            modelId, DateTimeOffset.UtcNow, []) { HarnessId = harnessId, Plan = plan, WorkspaceId = workspaceId,
                ReasoningEffort = reasoningEffort ?? model.DefaultReasoningEffort };
        if (plan.Profile is { } binding)
        {
            var registration = effective.registrations.Catalog.Providers[model.Provider];
            var provider = registration.Resolver?.BindRoute(model.Name, null, plan.ToolNames.Count > 0).Provider ?? registration.Provider;
            var maximum = provider?.ContextLimits ?? ModelContextLimits.Default;
            if (binding.ContextTokens is { } context)
            {
                var output = binding.OutputTokens ?? Math.Min(maximum.ReservedOutputTokens, Math.Max(1, context / 4));
                if (context > maximum.WindowTokens || output > (maximum.MaxOutputTokens ?? maximum.ReservedOutputTokens))
                    throw new ArgumentException("Profile context budget exceeds model capability.");
                session = session with { ContextLimits = new(context, output) };
            }
            try { effective.registrations.ResolveTools(session, plan, effective.options); }
            catch (InvalidOperationException error) { throw new ArgumentException("A required profile tool is unavailable for this session.", error); }
        }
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
        RequireLocal(session);
        if (session.Runs.Any(IsBlocking))
            throw new SessionBusyException();
        if (session.Plan.Profile?.ContextTokens is { } cap && (limits is null || limits.WindowTokens > cap ||
            session.Plan.Profile.OutputTokens is { } outputCap && limits.ReservedOutputTokens > outputCap && !defaultOutput))
            throw new ArgumentException("Context configuration exceeds the saved profile budget.");
        if (limits is not null)
        {
            if (!registrations.Catalog.Models.TryGetValue(session.ModelId, out var model))
                throw new ArgumentException("The session model is unavailable.");
            var registration = registrations.Catalog.Providers[model.Provider];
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
        return await store.CommitAsync(session with { ContextLimits = limits, UpdatedAt = DateTimeOffset.UtcNow }, session.Revision, ct);
    }

    public async Task<AgentSession?> ConfigureModelAsync(Guid id, string modelId, string? reasoningEffort, CancellationToken ct = default)
        => await ConfigureModelAsync(id, modelId, reasoningEffort, null, ct);

    public async Task<AgentSession?> ConfigureModelAsync(Guid id, string modelId, string? reasoningEffort, string? protocol, CancellationToken ct = default)
        => await ConfigureModelCoreAsync(id, modelId, reasoningEffort, protocol, null, ct);

    public Task<AgentSession?> ConfigureModelAsync(Guid id, string modelId, string? reasoningEffort, string? protocol,
        long expectedRevision, CancellationToken ct = default) => ConfigureModelCoreAsync(id, modelId, reasoningEffort, protocol, expectedRevision, ct);

    private async Task<AgentSession?> ConfigureModelCoreAsync(Guid id, string modelId, string? reasoningEffort, string? protocol,
        long? expectedRevision, CancellationToken ct)
    {
        using var operation = operations.Enter(id);
        var session = await store.GetAsync(id, ct);
        if (session is null) return null;
        RequireLocal(session);
        if (session.Runs.Any(IsBlocking))
            throw new SessionBusyException();
        RequireRevision(session, expectedRevision);
        CheckProfileModel(session.Plan, modelId);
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
        if (session.Plan.Profile is { ContextTokens: { } cap } binding)
        {
            limits ??= new(cap, binding.OutputTokens ?? Math.Min(maximum.ReservedOutputTokens, Math.Max(1, cap / 4)));
            if (limits.WindowTokens > cap || binding.OutputTokens is { } outputCap && limits.ReservedOutputTokens > outputCap)
                throw new ArgumentException("Saved model preference exceeds profile budget.");
        }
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

    internal IReadOnlyList<SkillDescriptor> ListSkills(AgentSession session)
    {
        if (session.Remote is not null) return [];
        var effective = ForPlan(session.Plan);
        CheckProfileModel(session.Plan, session.ModelId);
        return SkillAccess.List(session, effective.registrations, effective.options);
    }

    public IAsyncEnumerable<AgentEvent> RunAsync(RunTurnInput input, CancellationToken ct = default) =>
        Execute(new(input.SessionId, null, input.Prompt) { ExpectedSessionRevision = input.ExpectedRevision,
            Attachments = input.Attachments.ToArray(), TaskId = input.TaskId, Skill = input.Skill }, ct);

    internal IAsyncEnumerable<AgentEvent> RunTurnAsync(HarnessRunRequest request, CancellationToken ct) => Execute(request, ct);

    public IAsyncEnumerable<AgentEvent> DecideAsync(Guid id, Guid runId, ApprovalDecision decision,
        CancellationToken ct = default) => Execute(new(id, runId, null) { Decision = decision }, ct);

    public IAsyncEnumerable<AgentEvent> ContinueAsync(Guid id, Guid runId, int revision,
        CancellationToken ct = default) => ContinueAsync(new RunResumeInput(id, runId, revision), ct);

    public IAsyncEnumerable<AgentEvent> ContinueAsync(RunResumeInput input, CancellationToken ct = default) =>
        Execute(new(input.SessionId, input.RunId, null) { Revision = input.Revision }, ct);

    internal IAsyncEnumerable<AgentEvent> InvokeAsync(Guid sessionId, Guid invocationId, string? prompt,
        Guid? runId, int? revision, CancellationToken ct, string? taskId = null) =>
        Execute(new(sessionId, runId, prompt) { Revision = revision, InvocationId = invocationId, TaskId = taskId }, ct);

    private async IAsyncEnumerable<AgentEvent> Execute(HarnessRunRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await InitializeModelCallsAsync(ct);
        var session = await store.GetAsync(request.SessionId, ct) ?? throw new KeyNotFoundException();
        RequireLocal(session);
        if (request.RunId is null)
        {
            RequireRevision(session, request.ExpectedSessionRevision);
            request = request with { ExpectedSessionRevision = request.ExpectedSessionRevision ?? session.Revision };
        }
        var effective = ForPlan(session.Plan);
        CheckProfileModel(session.Plan, session.ModelId);
        await using var scope = await effective.Composition.OpenAsync();
        await foreach (var item in scope.Pipeline.Run(request,
            token => new RunExecution(store, effective.registrations, operations, effective.options, scope.Pipeline, effective.Composition.Identity)
                .ExecuteAsync(request, token), ct).WithCancellation(ct))
        {
            var visible = HarnessPipeline.PublicEvent(item);
            await scope.Pipeline.ObserveAsync(visible, ct);
            yield return visible;
        }
    }

    public IAsyncEnumerable<AgentEvent> RunWithAttachmentsAsync(Guid id, string prompt, IReadOnlyList<AgentAttachment> attachments,
        string? taskId = null, CancellationToken ct = default) => Execute(new(id, null, prompt) { Attachments = attachments.ToArray(), TaskId = taskId }, ct);

    public async Task ValidateAttachmentsAsync(Guid id, IReadOnlyList<AgentAttachment> attachments, CancellationToken ct)
    {
        var session = await store.GetAsync(id, ct) ?? throw new KeyNotFoundException();
        RequireLocal(session);
        var effective = ForPlan(session.Plan);
        var model = registrations.Catalog.Models[session.ModelId];
        var registration = registrations.Catalog.Providers[model.Provider];
        var tools = effective.registrations.ResolveTools(session, HarnessPlan.Compile(session.Plan), effective.options);
        var provider = registration.Resolver?.BindRoute(model.Name, session.Route, tools.Count > 0).Provider ?? registration.Provider!;
        AgentAttachment.Validate(attachments, provider.InputModalities);
        foreach (var message in session.Messages) AgentAttachment.Validate(message.Attachments, provider.InputModalities);
    }

    private static void RequireLocal(AgentSession session)
    { if (session.Remote is not null) throw new RemoteSessionOperationException(); }
}

public sealed class SessionBusyException() : Exception("This session already has an active operation.");
public sealed class ApprovalConflictException : Exception;

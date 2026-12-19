using System.Collections.ObjectModel;
using MinGo.Agents.Core;
using static MinGo.Agents.Harness.RunRecovery;

namespace MinGo.Agents.Harness;

public sealed class AgentRuntime
{
    private readonly ISessionStore store;
    private readonly RuntimeRegistrations registrations;
    private readonly SessionOperations operations = new();
    private readonly HarnessOptions options;
    private readonly HarnessComposition composition;
    private readonly SemaphoreSlim ledgerInitialization = new(1);
    private bool ledgerInitialized;
    private IReadOnlyDictionary<string, AgentRuntime> profileRuntimes =
        new ReadOnlyDictionary<string, AgentRuntime>(new Dictionary<string, AgentRuntime>(StringComparer.Ordinal));
    private readonly AgentSessionDirectory sessions;
    private readonly AgentSessionConfiguration configuration;
    private readonly AgentContextService context;
    private readonly AgentInteractionService interactions;
    private readonly AgentReconciliationService reconciliation;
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

    /// <summary>Creates a direct runtime without a middleware/policy composition. Hosts relying on builder-registered
    /// policies or approval composition must construct through <see cref="HarnessBuilder"/>.</summary>
    public static AgentRuntime CreateDirect(ISessionStore store, IEnumerable<ModelProviderRegistration> providers,
        IEnumerable<AgentModel> models, IEnumerable<AgentTool>? tools = null,
        IEnumerable<HarnessDefinition>? harnesses = null, HarnessOptions? options = null) =>
        new(store, providers, models, tools, harnesses, options, new HarnessComposition([], [], [], ""));

    internal AgentRuntime(ISessionStore store, IEnumerable<ModelProviderRegistration> providers,
        IEnumerable<AgentModel> models, IEnumerable<AgentTool>? tools,
        IEnumerable<HarnessDefinition>? harnesses, HarnessOptions? options, HarnessComposition composition,
        object? registrationGate = null)
    {
        this.store = store;
        this.composition = composition;
        this.options = (options ?? new()) with { ModelCalls = options?.ModelCalls ?? new InMemoryModelCallStore() };
        registrations = new(providers, models, tools ?? [AgentTool.UtcTime], harnesses ?? [], registrationGate);
        sessions = new(this);
        configuration = new(this);
        context = new(this);
        interactions = new(this);
        reconciliation = new(this);
    }

    internal ISessionStore Store => store;
    internal RuntimeRegistrations Registrations => registrations;
    internal SessionOperations Operations => operations;
    internal HarnessOptions Options => options;
    internal IReadOnlyDictionary<string, AgentRuntime> ProfileRuntimes => Volatile.Read(ref profileRuntimes);

    internal HarnessComposition Composition => composition;
    public string? DefaultHarnessId { get; private set; }

    public void SetModelCatalog(AgentModelCatalog next)
    {
        lock (registrations.Gate)
        {
            var profiles = ProfileRuntimes.Values.ToArray();
            foreach (var runtime in profiles)
                runtime.registrations.Replace(runtime.registrations.State with { Catalog = next });
            registrations.Replace(registrations.State with { Catalog = next });
        }
    }
    public bool TrySteer(Guid sessionId, Guid runId, string text) => operations.TrySteer(sessionId, runId, text);

    public AgentModel[] Models => registrations.Catalog.Models.Values.ToArray();

    public AgentToolDefinition[] ListTools()
    {
        AgentTool[] registered;
        lock (registrations.Gate)
            registered = [.. registrations.Tools.Values,
                .. ProfileRuntimes.Values.SelectMany(runtime => runtime.registrations.Tools.Values)];
        return registered.Concat(options.GeneralTools?.Invoke() ?? []).DistinctBy(tool => tool.Definition.Name)
            .Select(tool => tool.Definition).OrderBy(tool => tool.Name, StringComparer.Ordinal).ToArray();
    }

    public void SetTools(IEnumerable<AgentTool> tools)
    {
        var next = RuntimeRegistrations.FreezeTools(tools);
        lock (registrations.Gate)
        {
            var root = registrations.State;
            // Validate every target before publishing so a collision cannot partially update profile runtimes.
            var profileUpdates = ProfileRuntimes.Values.Select(runtime =>
            {
                var current = runtime.registrations.State;
                var merged = RuntimeRegistrations.FreezeTools(next.Values.Concat(current.Tools.Values
                    .Where(tool => !root.Tools.ContainsKey(tool.Definition.Name))));
                return (runtime.registrations, Next: current with { Tools = merged });
            }).ToArray();
            foreach (var (target, state) in profileUpdates) target.Replace(state);
            registrations.Replace(root with { Tools = next });
        }
    }

    public HarnessDefinition[] ListHarnesses() => registrations.Plans.Values.ToArray();

    public bool IsRunning(Guid id) => operations.IsRunning(id);

    /// <summary>Opaque identity of the effective execution configuration; resolves default routes without executing a model/tool.</summary>
    public async Task<string?> GetExecutionIdentityAsync(Guid id, CancellationToken ct = default)
    {
        var session = await store.GetAsync(id, ct);
        if (session is null) return null;
        if (session.Remote is not null) return HarnessComposition.Hash(new { session.Remote, session.Plan });
        var (effective, model, registration, tools) = ResolveSessionExecution(session);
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

    // Session directory
    /// <summary>Lists sessions with read-time recovery projection applied to idle local runs. Projected
    /// paused/interrupted/needs_reconciliation states and derived revisions are not persisted until a mutating
    /// operation commits; see <see cref="RunRecovery.RecoverInterrupted"/>.</summary>
    public Task<AgentSession[]> ListAsync(CancellationToken ct = default) => sessions.ListAsync(ct);
    /// <summary>Returns a session with read-time recovery projection applied to idle local runs. Projected
    /// paused/interrupted/needs_reconciliation states and derived revisions are not persisted until a mutating
    /// operation commits; see <see cref="RunRecovery.RecoverInterrupted"/>.</summary>
    public Task<AgentSession?> GetAsync(Guid id, CancellationToken ct = default) => sessions.GetAsync(id, ct);
    public Task<AgentSession> CreateAsync(string modelId, string? title, string harnessId, Guid? workspaceId = null,
        string? reasoningEffort = null, CancellationToken ct = default) =>
        sessions.CreateAsync(modelId, title, harnessId, workspaceId, reasoningEffort, ct);
    public Task<bool> DeleteAsync(Guid id, CancellationToken ct = default) => sessions.DeleteAsync(id, ct);
    public Task<AgentSession?> RenameAsync(Guid id, string title, CancellationToken ct = default) => sessions.RenameAsync(id, title, ct);

    // Session configuration
    public Task<AgentSession?> ConfigureContextAsync(Guid id, ModelContextLimits? limits, CancellationToken ct = default)
        => configuration.ConfigureContextAsync(id, limits, ct);
    /// <summary>Select a session window; the SDK chooses an output allowance independently of model output capability.</summary>
    public Task<AgentSession?> ConfigureContextWindowAsync(Guid id, int windowTokens, CancellationToken ct = default)
        => configuration.ConfigureContextWindowAsync(id, windowTokens, ct);
    public Task<AgentSession?> ConfigureModelAsync(Guid id, string modelId, string? reasoningEffort, CancellationToken ct = default)
        => configuration.ConfigureModelAsync(id, modelId, reasoningEffort, ct);
    public Task<AgentSession?> ConfigureModelAsync(Guid id, string modelId, string? reasoningEffort, string? protocol, CancellationToken ct = default)
        => configuration.ConfigureModelAsync(id, modelId, reasoningEffort, protocol, ct);
    public Task<AgentSession?> ConfigureModelAsync(Guid id, string modelId, string? reasoningEffort, string? protocol,
        long expectedRevision, CancellationToken ct = default)
        => configuration.ConfigureModelAsync(id, modelId, reasoningEffort, protocol, expectedRevision, ct);
    public Task<AgentSession?> ConfigureAutoContextAsync(Guid id, bool enabled, CancellationToken ct = default)
        => configuration.ConfigureAutoContextAsync(id, enabled, ct);
    public Task<AgentSession?> ConfigureWorkspaceAsync(Guid id, Guid? workspaceId, long expectedRevision, CancellationToken ct = default)
        => configuration.ConfigureWorkspaceAsync(id, workspaceId, expectedRevision, ct);

    // Context
    public Task<SessionContextSnapshot?> GetContextAsync(Guid id, CancellationToken ct = default) => context.GetContextAsync(id, ct);
    public Task<AgentSession?> CompressContextAsync(Guid id, CancellationToken ct = default) => context.CompressContextAsync(id, ct);

    // Interactions
    // A receipt is independent of the lifetime of the HTTP request and the execution stream.
    public Task<(InteractionReceipt Receipt, bool Replay)> AcceptInteractionAsync(Guid sessionId, Guid runId,
        Guid interactionId, InteractionSubmission response, CancellationToken ct = default) =>
        interactions.AcceptInteractionAsync(sessionId, runId, interactionId, response, ct);
    public Task CancelInteractionAsync(Guid sessionId, Guid runId, Guid interactionId, int revision,
        CancellationToken ct = default) => interactions.CancelInteractionAsync(sessionId, runId, interactionId, revision, ct);
    /// <summary>Revoke a paused skill run without authorizing another tool or model call.
    /// Waiting interactions use CancelInteractionAsync. Unknown effects still require reconciliation.</summary>
    public Task CancelPausedSkillAsync(Guid sessionId, Guid runId, int revision, CancellationToken ct = default) =>
        interactions.CancelPausedSkillAsync(sessionId, runId, revision, ct);

    // Reconciliation
    public Task<RunRecoveryInfo?> GetRecoveryAsync(Guid sessionId, Guid runId, CancellationToken ct = default) =>
        reconciliation.GetRecoveryAsync(sessionId, runId, ct);
    /// <summary>Records an operator decision atomically; never invokes a model, middleware or tool.</summary>
    public Task<AgentSession> ReconcileAsync(Guid sessionId, Guid runId, ReconciliationDecision decision, CancellationToken ct = default) =>
        reconciliation.ReconcileAsync(sessionId, runId, decision, ct);

    public IAsyncEnumerable<AgentEvent> RunAsync(Guid id, string prompt, CancellationToken ct = default) =>
        RunAsync(id, prompt, null, ct);

    public IAsyncEnumerable<AgentEvent> RunAsync(Guid id, string prompt, string? taskId,
        CancellationToken ct = default) => Execute(new(id, null, prompt) { TaskId = taskId }, ct);

    public IReadOnlyList<SkillDescriptor> ListSkills(AgentSession session)
    {
        if (session.Remote is not null) return [];
        var effective = ForPlan(session.Plan);
        CheckProfileModel(session.Plan, session.ModelId);
        return SkillAccess.List(session, effective.registrations, effective.options);
    }

    public IAsyncEnumerable<AgentEvent> RunAsync(RunTurnInput input, CancellationToken ct = default) =>
        Execute(new(input.SessionId, null, input.Prompt) { ExpectedSessionRevision = input.ExpectedRevision,
            Attachments = input.Attachments.ToArray(), TaskId = input.TaskId, Skill = input.Skill }, ct);

    public IAsyncEnumerable<AgentEvent> RunTurnAsync(HarnessRunRequest request, CancellationToken ct) => Execute(request, ct);

    public IAsyncEnumerable<AgentEvent> DecideAsync(Guid id, Guid runId, ApprovalDecision decision,
        CancellationToken ct = default) => Execute(new(id, runId, null) { Decision = decision }, ct);

    public IAsyncEnumerable<AgentEvent> ContinueAsync(Guid id, Guid runId, int revision,
        CancellationToken ct = default) => ContinueAsync(new RunResumeInput(id, runId, revision), ct);

    public IAsyncEnumerable<AgentEvent> ContinueAsync(RunResumeInput input, CancellationToken ct = default) =>
        Execute(new(input.SessionId, input.RunId, null) { Revision = input.Revision }, ct);

    public IAsyncEnumerable<AgentEvent> InvokeAsync(Guid sessionId, Guid invocationId, string? prompt,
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
        var (_, model, registration, tools) = ResolveSessionExecution(session);
        var provider = registration.Resolver?.BindRoute(model.Name, session.Route, tools.Count > 0).Provider ?? registration.Provider!;
        AgentAttachment.Validate(attachments, provider.InputModalities);
        foreach (var message in session.Messages) AgentAttachment.Validate(message.Attachments, provider.InputModalities);
    }

    internal void AttachProfiles(IEnumerable<(AgentRuntime Runtime, HarnessDefinition Plan)> profiles, string? defaultId)
    {
        lock (registrations.Gate)
        {
            var entries = profiles.ToArray();
            var next = new Dictionary<string, AgentRuntime>(ProfileRuntimes, StringComparer.Ordinal);
            foreach (var (runtime, plan) in entries)
                next.Add(plan.Profile!.ExecutionId, runtime);
            registrations.AddPlans(entries.Select(entry => entry.Plan));
            Volatile.Write(ref profileRuntimes, new ReadOnlyDictionary<string, AgentRuntime>(next));
            DefaultHarnessId = defaultId;
        }
    }

    internal AgentRuntime ForPlan(HarnessDefinition plan) => plan.Profile is null ? this
        : ProfileRuntimes.GetValueOrDefault(plan.Profile.ExecutionId) ?? throw new HarnessProfileCompatibilityException();

    internal static void CheckProfileModel(HarnessDefinition plan, string modelId)
    {
        if (plan.Profile is { Models.Count: > 0 } binding && binding.Models.All(model => model.Id != modelId))
            throw new ArgumentException("The model is outside the saved profile's allowed models.");
    }

    internal static void RequireLocal(AgentSession session)
    { if (session.Remote is not null) throw new RemoteSessionOperationException(); }

    internal static void RequireRevision(AgentSession session, long? revision)
    {
        if (revision is < 0) throw new ArgumentOutOfRangeException(nameof(revision));
        if (revision is { } expected && expected != session.Revision)
            throw new SessionRevisionConflictException(session.Id, expected, session.Revision);
    }

    /// <summary>Single guarded mutation entry for idle local sessions: lease, blocking check, revision check and commit.</summary>
    internal async Task<AgentSession?> MutateSessionAsync(Guid id, long? expectedRevision,
        Func<AgentSession, AgentSession> mutate, CancellationToken ct)
    {
        using var operation = operations.Enter(id);
        var session = await store.GetAsync(id, ct);
        if (session is null) return null;
        RequireLocal(session);
        if (session.Runs.Any(IsBlocking)) throw new SessionBusyException();
        RequireRevision(session, expectedRevision);
        var updated = mutate(session);
        if (ReferenceEquals(updated, session)) return session;
        return await store.CommitAsync(updated, session.Revision, ct);
    }

    /// <summary>Single model resolution chain for a session: effective runtime, model, provider registration and resolved tools.</summary>
    internal (AgentRuntime Runtime, AgentModel Model, ModelProviderRegistration Registration, IReadOnlyDictionary<string, AgentTool> Tools)
        ResolveSessionExecution(AgentSession session)
    {
        var effective = ForPlan(session.Plan);
        var catalog = effective.registrations.Catalog;
        if (!catalog.Models.TryGetValue(session.ModelId, out var model))
            throw new InvalidOperationException("Session model unavailable.");
        var registration = catalog.Providers[model.Provider];
        var tools = effective.registrations.ResolveTools(session, HarnessPlan.Compile(session.Plan), effective.options);
        return (effective, model, registration, tools);
    }
}

public sealed class SessionBusyException() : Exception("This session already has an active operation.");
public sealed class ApprovalConflictException : Exception;

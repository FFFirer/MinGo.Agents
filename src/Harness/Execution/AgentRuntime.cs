using System.Runtime.CompilerServices;

using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

public sealed class AgentRuntime(ISessionStore store, IEnumerable<IModelProvider> providers,
    IEnumerable<AgentModel> models, TurnAdmission? admission = null, IEnumerable<AgentTool>? tools = null,
    IEnumerable<HarnessPreset>? presets = null, Func<Guid, IReadOnlyList<AgentTool>>? workspaceTools = null,
    Func<ModelCall, ModelCost?>? price = null)
{
    public int HistoryCharacterBudget
    {
        get => historyCharacterBudget;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            historyCharacterBudget = value;
        }
    }

    private readonly int historyCharacterBudget = 128_000;

    private volatile Dictionary<string, AgentTool> toolRegistry = (tools ?? [AgentTool.UtcTime])
        .ToDictionary(tool => tool.Definition.Name, StringComparer.Ordinal);

    private volatile AgentModelCatalog catalog = new(providers, models);
    private readonly Dictionary<string, HarnessPreset> presetRegistry = (presets ?? HarnessPreset.BuiltIn)
        .Select(FreezePreset).ToDictionary(preset => preset.Id, StringComparer.Ordinal);

    private static HarnessPreset FreezePreset(HarnessPreset preset)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(preset.Id);
        ArgumentOutOfRangeException.ThrowIfNegative(preset.MaxToolRounds);
        var names = preset.ToolNames.ToHashSet(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var remainingRounds = preset.MaxToolRounds;
        foreach (var stage in preset.Stages)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(stage.Id);
            if (!ids.Add(stage.Id) || stage.MaxToolRounds < 0 || stage.MaxToolRounds > remainingRounds ||
                stage.ToolNames.Any(name => !names.Contains(name)))
                throw new ArgumentException($"Invalid stage '{stage.Id}' in preset '{preset.Id}'.", nameof(preset));
            remainingRounds -= stage.MaxToolRounds;
        }
        return preset with
        {
            ToolNames = Array.AsReadOnly(preset.ToolNames.ToArray()),
            Stages = Array.AsReadOnly(preset.Stages.Select(stage => stage with
            {
                ToolNames = Array.AsReadOnly(stage.ToolNames.ToArray())
            }).ToArray())
        };
    }

    public void SetModelCatalog(AgentModelCatalog next) => catalog = next;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> active = new();

    public AgentModel[] Models => catalog.Models.Values.ToArray();

    public AgentToolDefinition[] ListTools() => toolRegistry.Values.Select(tool => tool.Definition)
        .OrderBy(tool => tool.Name, StringComparer.Ordinal).ToArray();

    public void SetTools(IEnumerable<AgentTool> tools) =>
        toolRegistry = tools.ToDictionary(tool => tool.Definition.Name, StringComparer.Ordinal);

    public HarnessPreset[] ListPresets() => presetRegistry.Values.ToArray();

    public bool IsRunning(Guid id) => active.TryGetValue(id, out var running) && running;

    public async Task<AgentSession[]> ListAsync(CancellationToken ct = default)
    {
        var sessions = await store.ListAsync(ct);
        var result = new List<AgentSession>(sessions.Length);
        foreach (var session in sessions)
        {
            var current = SessionRecovery.HasUnfinishedRuns(session) ? await GetAsync(session.Id, ct) : session;
            if (current is not null)
                result.Add(current);
        }
        return result.ToArray();
    }

    public async Task<AgentSession?> GetAsync(Guid id, CancellationToken ct = default)
    {
        var snapshot = await store.GetAsync(id, ct);
        if (snapshot is null || !SessionRecovery.HasUnfinishedRuns(snapshot) || !active.TryAdd(id, false))
            return snapshot;
        try { return await LoadAndRecoverAsync(id, ct); }
        finally { active.TryRemove(id, out _); }
    }

    public Task<AgentSession> CreateAsync(string modelId, string? title = null, CancellationToken ct = default) =>
        CreateAsync(modelId, title, null, ct);

    public Task<AgentSession> CreateAsync(string modelId, string? title, string? presetId, CancellationToken ct) =>
        CreateAsync(modelId, title, presetId, null, ct);

    public async Task<AgentSession> CreateAsync(string modelId, string? title, string? presetId, Guid? workspaceId, CancellationToken ct)
    {
        if (!catalog.Models.ContainsKey(modelId))
            throw new ArgumentException("Unknown model.");
        if (presetId is not null && !presetRegistry.ContainsKey(presetId))
            throw new ArgumentException("Unknown harness preset.", nameof(presetId));

        var session = new AgentSession(Guid.NewGuid(), string.IsNullOrWhiteSpace(title) ? "新会话" : title.Trim(),
            modelId, DateTimeOffset.UtcNow, []) { PresetId = presetId, WorkspaceId = workspaceId };
        await store.SaveAsync(session, ct);
        return session;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        Enter(id);
        try { return await store.DeleteAsync(id, ct); }
        finally { active.TryRemove(id, out _); }
    }

    public async Task<AgentSession?> RenameAsync(Guid id, string title, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        Enter(id);
        try
        {
            var session = await LoadAndRecoverAsync(id, ct);
            if (session is null) return null;
            session = session with { Title = title.Trim(), UpdatedAt = DateTimeOffset.UtcNow };
            await store.SaveAsync(session, ct);
            return session;
        }
        finally { active.TryRemove(id, out _); }
    }

    public IAsyncEnumerable<AgentEvent> RunAsync(Guid id, string prompt, CancellationToken ct = default) =>
        RunAsync(id, prompt, null, ct);

    public async IAsyncEnumerable<AgentEvent> RunAsync(Guid id, string prompt, string? taskId,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        Enter(id, running: true);
        string? admittedProvider = null;
        AgentSession? session = null;
        AgentRun? run = null;
        using var trace = AgentDiagnostics.Source.StartActivity("invoke_agent");
        trace?.SetTag("gen_ai.conversation.id", id.ToString());
        var modelCalls = new List<ModelCall>();
        var executions = new List<ToolExecution>();
        var output = "";
        var stages = new List<HarnessStageRun>();
        var streamingOutput = false;
        var saved = false;
        AgentLoop? loop = null;
        try
        {
            session = await LoadAndRecoverAsync(id, ct) ?? throw new KeyNotFoundException();
            var current = catalog;
            if (!current.Models.TryGetValue(session.ModelId, out var model))
                throw new InvalidOperationException("The session model is no longer configured.");
            var provider = current.Providers[model.Provider];
            ct.ThrowIfCancellationRequested();
            admission?.Enter(model.Provider);
            admittedProvider = model.Provider;
            var input = new AgentMessage("user", prompt.Trim());
            var turnContext = new TurnContext(session.Messages, input, HistoryCharacterBudget);
            var preset = session.PresetId is { } presetId
                ? presetRegistry.GetValueOrDefault(presetId)
                    ?? throw new InvalidOperationException("The session harness preset is no longer configured.")
                : null;
            var registered = toolRegistry;
            if (preset is not null && session.WorkspaceId is { } workspace && workspaceTools is not null)
                registered = registered.Values.Concat(workspaceTools(workspace))
                    .ToDictionary(tool => tool.Definition.Name, StringComparer.Ordinal);
            var allowedTools = preset is null ? registered : registered
                .Where(entry => preset.ToolNames.Contains(entry.Key, StringComparer.Ordinal))
                .ToDictionary(StringComparer.Ordinal);
            run = new AgentRun(Guid.NewGuid(), model.Id, prompt.Trim(), DateTimeOffset.UtcNow, "running", [])
            {
                TaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim(),
                TraceId = trace?.TraceId.ToString()
            };
            await SaveRunAsync(session, run, ct);
            yield return new AgentEvent("run_start") { RunId = run.Id };
            IReadOnlyList<HarnessStage?> plan = [null];
            if (preset is { Stages.Count: > 0 })
                plan = preset.Stages;
            for (var index = 0; index < plan.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var stage = plan[index];
                streamingOutput = index == plan.Count - 1;
                var context = turnContext.ForStage(preset, stage);
                var stageTools = stage is null ? allowedTools : allowedTools
                    .Where(entry => stage.ToolNames.Contains(entry.Key, StringComparer.Ordinal))
                    .ToDictionary(StringComparer.Ordinal);
                var currentLoop = new AgentLoop();
                loop = currentLoop;
                if (stage is not null)
                {
                    stages.Add(new(stage.Id, stage.Name, "running", DateTimeOffset.UtcNow));
                    await SaveProgressAsync(ct);
                    yield return new AgentEvent("stage_start", stage.Name) { RunId = run.Id, StageId = stage.Id };
                }

                await foreach (var update in currentLoop.RunAsync(id, run.Id, provider, model, context, stageTools,
                    stage?.MaxToolRounds ?? preset?.MaxToolRounds ?? 3, finishWithoutTools: preset is not null,
                    stageId: stage?.Id, checkpoint: SaveProgressAsync, price: price, ct: ct))
                {
                    if (streamingOutput || update.Type != "delta")
                        yield return update;
                }

                modelCalls.AddRange(currentLoop.ModelCalls);
                executions.AddRange(currentLoop.Tools);
                loop = null;
                if (streamingOutput)
                    output = currentLoop.Output;
                else
                    turnContext.AddHandoff(stage!.Id, currentLoop.Output);

                if (stage is not null)
                {
                    stages[^1] = stages[^1] with { Status = "completed", EndedAt = DateTimeOffset.UtcNow };
                    await SaveProgressAsync(ct);
                    yield return new AgentEvent("stage_done", stage.Name) { RunId = run.Id, StageId = stage.Id };
                }
            }

            Task SaveProgressAsync(CancellationToken token) => SaveRunAsync(session, run with
            {
                Stages = stages.ToArray(), ModelCalls = [.. modelCalls, .. (loop?.ModelCalls ?? [])],
                Tools = [.. executions, .. (loop?.Tools ?? [])],
                Output = streamingOutput && loop is not null ? loop.Output : output
            }, token);

            AgentMessage[] history = [.. session.Messages, input, new("assistant", output)];
            await SaveRunAsync(session with { Messages = history }, run with
            {
                Status = "completed", Stages = stages.ToArray(), ModelCalls = modelCalls.ToArray(), Tools = executions.ToArray(), Output = output,
                AssistantMessageIndex = history.Length - 1,
                EndedAt = DateTimeOffset.UtcNow
            }, ct);
            saved = true;
            admission?.Exit(admittedProvider);
            admittedProvider = null;
            yield return new AgentEvent("done") { RunId = run.Id };
        }
        finally
        {
            try
            {
                if (!saved && run is not null && session is not null)
                {
                    var tools = executions.Concat(loop?.Tools ?? []).Select(execution => execution.Status switch
                    {
                        "running" => execution with { Status = "unknown" },
                        "pending" => execution with { Status = "skipped" },
                        _ => execution
                    }).ToArray();
                    var status = ct.IsCancellationRequested ? "cancelled" : "interrupted";
                    if (stages.Count > 0 && stages[^1].Status == "running")
                        stages[^1] = stages[^1] with { Status = status, EndedAt = DateTimeOffset.UtcNow };
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await SaveRunAsync(session, run with
                    {
                        Status = status, Stages = stages.ToArray(), Tools = tools,
                        ModelCalls = [.. modelCalls, .. (loop?.ModelCalls ?? [])],
                        Output = streamingOutput && loop is not null ? loop.Output : output,
                        EndedAt = DateTimeOffset.UtcNow
                    }, cleanup.Token);
                }
            }
            finally
            {
                if (admittedProvider is not null) admission?.Exit(admittedProvider);
                active.TryRemove(id, out _);
            }
        }
    }

    // Called while this runtime owns the per-session operation slot.
    private async Task<AgentSession?> LoadAndRecoverAsync(Guid id, CancellationToken ct)
    {
        var session = await store.GetAsync(id, ct);
        if (session is null || !SessionRecovery.HasUnfinishedRuns(session))
            return session;
        var recovered = SessionRecovery.Reconcile(session, DateTimeOffset.UtcNow);
        await store.SaveAsync(recovered, ct);
        return recovered;
    }

    private Task SaveRunAsync(AgentSession session, AgentRun run, CancellationToken ct) =>
        store.SaveAsync(session with { Runs = [.. session.Runs, run], UpdatedAt = DateTimeOffset.UtcNow }, ct);

    private void Enter(Guid id, bool running = false)
    {
        if (!active.TryAdd(id, running)) throw new SessionBusyException();
    }
}

public sealed class SessionBusyException : Exception
{
    public SessionBusyException() : base("This session already has an active operation.") { }
}

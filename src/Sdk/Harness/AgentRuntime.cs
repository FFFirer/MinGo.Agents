using System.Runtime.CompilerServices;

using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

public sealed class AgentRuntime(ISessionStore store, IEnumerable<ModelProviderRegistration> providers,
    IEnumerable<AgentModel> models, TurnAdmission? admission = null, IEnumerable<AgentTool>? tools = null,
    IEnumerable<HarnessDefinition>? harnesses = null, Func<Guid, IReadOnlyList<AgentTool>>? workspaceTools = null,
    Func<ModelCall, ModelCost?>? price = null, Func<ToolCall, bool>? requiresApproval = null,
    Func<Guid, ProjectRules?>? workspaceRules = null,
    Func<IReadOnlyList<AgentTool>>? generalTools = null)
{
    private volatile Dictionary<string, AgentTool> toolRegistry = (tools ?? [AgentTool.UtcTime])
        .ToDictionary(tool => tool.Definition.Name, StringComparer.Ordinal);

    private volatile AgentModelCatalog catalog = new(providers, models);
    private readonly Dictionary<string, HarnessDefinition> harnessRegistry = (harnesses ?? Array.Empty<HarnessDefinition>())
        .Select(HarnessPlan.Compile).ToDictionary(preset => preset.Id, StringComparer.Ordinal);

    internal HarnessPipeline Pipeline { get; init; } = new([], [], []);

    public void SetModelCatalog(AgentModelCatalog next) => catalog = next;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> active = new();

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Session, Guid Run), SteeringInbox> steering = new();

    public bool TrySteer(Guid sessionId, Guid runId, string text) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= 32000 &&
        steering.TryGetValue((sessionId, runId), out var inbox) && inbox.TryAdd(text.Trim());

    private sealed class SteeringInbox
    {
        private readonly System.Threading.Channels.Channel<string> pending =
            System.Threading.Channels.Channel.CreateBounded<string>(1);

        public bool TryAdd(string text) => pending.Writer.TryWrite(text);
        public string? Take() => pending.Reader.TryRead(out var text) ? text : null;
        public void Close() => pending.Writer.TryComplete();
    }

    public AgentModel[] Models => catalog.Models.Values.ToArray();

    public AgentToolDefinition[] ListTools() => toolRegistry.Values.Concat(generalTools?.Invoke() ?? []).Select(tool => tool.Definition)
        .OrderBy(tool => tool.Name, StringComparer.Ordinal).ToArray();

    public void SetTools(IEnumerable<AgentTool> tools) =>
        toolRegistry = tools.ToDictionary(tool => tool.Definition.Name, StringComparer.Ordinal);

    public HarnessDefinition[] ListHarnesses() => harnessRegistry.Values.ToArray();

    public bool IsRunning(Guid id) => active.TryGetValue(id, out var running) && running;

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
        if (!catalog.Models.TryGetValue(modelId, out var model))
            throw new ArgumentException("Unknown model.");
        if (reasoningEffort is not null && !model.ReasoningEfforts.Contains(reasoningEffort))
            throw new ArgumentException("Unsupported model reasoning effort.", nameof(reasoningEffort));
        if (string.IsNullOrWhiteSpace(harnessId) || !harnessRegistry.TryGetValue(harnessId, out var plan))
            throw new ArgumentException("Unknown harness.", nameof(harnessId));

        var session = new AgentSession(Guid.NewGuid(), string.IsNullOrWhiteSpace(title) ? "新会话" : title.Trim(),
            modelId, DateTimeOffset.UtcNow, []) { HarnessId = harnessId, Plan = plan, WorkspaceId = workspaceId,
                ReasoningEffort = reasoningEffort ?? model.DefaultReasoningEffort };
        return await store.CommitAsync(session, null, ct);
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
            var session = await store.GetAsync(id, ct);
            if (session is null) return null;
            session = session with { Title = title.Trim(), UpdatedAt = DateTimeOffset.UtcNow };
            return await store.CommitAsync(session, session.Revision, ct);
        }
        finally { active.TryRemove(id, out _); }
    }

    public IAsyncEnumerable<AgentEvent> RunAsync(Guid id, string prompt, CancellationToken ct = default) =>
        RunAsync(id, prompt, null, ct);

    public IAsyncEnumerable<AgentEvent> RunAsync(Guid id, string prompt, string? taskId,
        CancellationToken ct = default) => Pipeline.Run(new(id, null, prompt), token => ExecuteAsync(id, prompt, taskId, null, null, token), ct);

    public IAsyncEnumerable<AgentEvent> DecideAsync(Guid id, Guid runId, ApprovalDecision decision,
        CancellationToken ct = default) => Pipeline.Run(new(id, runId, null), token => ExecuteAsync(id, null, null, runId, decision, token), ct);

    public IAsyncEnumerable<AgentEvent> ContinueAsync(Guid id, Guid runId, int revision,
        CancellationToken ct = default) => ContinueAsync(new RunResumeInput(id, runId, revision), ct);

    public IAsyncEnumerable<AgentEvent> ContinueAsync(RunResumeInput input, CancellationToken ct = default) =>
        Pipeline.Run(new(input.SessionId, input.RunId, null),
            token => ExecuteAsync(input.SessionId, null, null, input.RunId, null, token, input.Revision), ct);

    internal IAsyncEnumerable<AgentEvent> InvokeAsync(Guid sessionId, Guid invocationId, string? prompt,
        Guid? runId, int? revision, CancellationToken ct) =>
        Pipeline.Run(new(sessionId, runId, prompt),
            token => ExecuteAsync(sessionId, prompt, null, runId, null, token, revision, invocationId), ct);

    private async IAsyncEnumerable<AgentEvent> ExecuteAsync(Guid id, string? prompt, string? taskId,
        Guid? resumeId, ApprovalDecision? decision, [EnumeratorCancellation] CancellationToken ct, int? revision = null, Guid? invocationId = null)
    {
        if (resumeId is null) ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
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
        var stageIndex = 0;
        string? currentStageId = null;
        ModelCall StampCall(ModelCall call) => PriceCall(call with { StageId = currentStageId });
        ToolExecution StampTool(ToolExecution tool) => tool with { StageId = currentStageId };
        var stageOutputs = new List<StageOutput>();
        var saved = false;
        AgentLoop? loop = null;
        var inbox = new SteeringInbox();
        long? committedRevision = null;

        async Task SaveRunAsync(AgentSession snapshot, AgentRun updatedRun, CancellationToken token)
        {
            var committed = await store.CommitAsync(snapshot with
            {
                Runs = snapshot.Runs.Any(item => item.Id == updatedRun.Id)
                    ? snapshot.Runs.Select(item => item.Id == updatedRun.Id ? updatedRun : item).ToArray()
                    : [.. snapshot.Runs, updatedRun],
                UpdatedAt = DateTimeOffset.UtcNow
            }, committedRevision ?? snapshot.Revision, token);
            committedRevision = committed.Revision;
        }

        try
        {
            session = await store.GetAsync(id, ct) ?? throw new KeyNotFoundException();
            session = session with { Runs = session.Runs.Select(RecoverInterrupted).ToArray() };
            var paused = session.Runs.LastOrDefault(item => item.Status is "waiting_for_human" or "paused");
            if (resumeId is null && paused is not null) throw new SessionBusyException();
            AgentRun? previous = null;
            if (resumeId is not null)
            {
                previous = session.Runs.FirstOrDefault(item => item.Id == resumeId) ?? throw new KeyNotFoundException();
                if (revision is { } expected)
                {
                    if (previous.Status != "paused" || previous.Revision != expected || previous.Continuation is null)
                        throw new ApprovalConflictException();
                }
                else
                {
                    var recorded = previous.Decisions.FirstOrDefault(item => item.Id == decision!.Id);
                    if (recorded is not null)
                    {
                        if (recorded != decision) throw new ApprovalConflictException();
                        if (previous.Status == "waiting_for_human")
                            yield return new AgentEvent("approval_required") { RunId = previous.Id };
                        else if (previous.Status == "paused")
                            yield return new AgentEvent("run_paused") { RunId = previous.Id };
                        else
                            yield return new AgentEvent("done") { RunId = previous.Id };
                        yield break;
                    }
                    if (previous.Status != "waiting_for_human" || previous.ApprovalId != decision!.Id ||
                        previous.Revision != decision.Revision || previous.Continuation is null)
                        throw new ApprovalConflictException();
                }
            }

            var input = previous?.Input ?? prompt!.Trim();
            var current = catalog;
            if (!current.Models.TryGetValue(session.ModelId, out var model))
                throw new InvalidOperationException("The session model is no longer configured.");
            var registration = current.Providers[model.Provider];
            var provider = registration.Provider;
            ct.ThrowIfCancellationRequested();
            admission?.Enter(model.Provider);
            admittedProvider = model.Provider;
            var history = session.Messages.ToList();
            history.Add(new AgentMessage("user", input));
            var preset = HarnessPlan.Compile(session.Plan);
            if (previous?.PlanId is { } planId && planId != preset.Id ||
                previous?.PlanVersion is { } planVersion && planVersion != preset.Version)
                throw new InvalidOperationException("The run does not match the saved harness plan.");
            var registered = toolRegistry;
            if (session.WorkspaceId is { } workspace && workspaceTools is not null)
                registered = registered.Values.Concat(workspaceTools(workspace))
                    .ToDictionary(tool => tool.Definition.Name, StringComparer.Ordinal);
            var allowedTools = registered
                .Where(entry => preset.ToolNames.Contains(entry.Key, StringComparer.Ordinal))
                .Concat(preset.Id == "general" && generalTools is not null
                    ? generalTools().Select(tool => KeyValuePair.Create(tool.Definition.Name, tool)) : [])
                .ToDictionary(StringComparer.Ordinal);
            if (preset.RequiredTools.Any(name => !allowedTools.ContainsKey(name)))
                throw new InvalidOperationException("A required harness tool is unavailable.");
            if (registration.Resolver is { } routable)
            {
                var (binding, boundProvider) = routable.BindRoute(model.Name, session.Route, allowedTools.Count > 0,
                    requireUnambiguous: previous is not null);
                provider = boundProvider;
                session = session with { Route = binding };
            }
            else if (session.Route is not null)
            {
                throw new InvalidOperationException("The session's bound model route is unavailable.");
            }
            if (decision?.Approved == true && previous?.Continuation is { } pending &&
                !allowedTools.ContainsKey(pending.Pending[0].Call.Name))
                throw new ApprovalConflictException();

            provider = Pipeline.Wrap(provider ?? throw new InvalidOperationException("The model provider is unavailable."));
            allowedTools = allowedTools.ToDictionary(entry => entry.Key, entry => Pipeline.Wrap(entry.Value), StringComparer.Ordinal);

            var rules = previous is null && session.WorkspaceId is { } ruleWorkspace
                ? workspaceRules?.Invoke(ruleWorkspace) : null;
            run = previous is null ? new AgentRun(invocationId ?? Guid.NewGuid(), model.Id, input, DateTimeOffset.UtcNow, "running", [])
            {
                ProjectRuleSource = rules?.Source, ProjectRuleText = rules?.Text,
                TaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim(),
                TraceId = trace?.TraceId.ToString(), PlanId = preset.Id, PlanVersion = preset.Version
            } : previous with
            {
                Status = "running", ApprovalId = null, PauseReason = null, EndedAt = null,
                Revision = revision.HasValue ? checked(previous.Revision + 1) : previous.Revision,
                ToolRoundBudget = previous.PauseReason == "tool_budget"
                    ? checked(previous.ToolRoundBudget!.Value + 1) : previous.ToolRoundBudget,
                Decisions = decision is null ? previous.Decisions : [.. previous.Decisions, decision]
            };
            if (previous is not null)
            {
                modelCalls.AddRange(previous.ModelCalls);
                executions.AddRange(previous.Tools.Take(previous.Tools.Count - previous.Continuation!.Pending.Count));
                stages.AddRange(previous.Stages);
                if (stages.Count > 0)
                    stages[^1] = stages[^1] with { Status = "running" };
            }
            stageIndex = previous?.StageIndex ?? 0;
            stageOutputs.AddRange(previous?.StageOutputs ?? []);
            if (invocationId is { } invocation)
            {
                if (session.Runs.Any(existing => existing.InvocationIds.Contains(invocation) ||
                    (previous is null && existing.Id == invocation)))
                    throw new ApprovalConflictException();
                run = run with { InvocationIds = [.. run.InvocationIds, invocation] };
            }
            await SaveRunAsync(session, run, ct);
            steering.TryAdd((id, run.Id), inbox);
            yield return new AgentEvent("run_start") { RunId = run.Id };
            if (run.ProjectRuleSource is { } source)
                yield return new AgentEvent("project_rules", source) { RunId = run.Id };
            IReadOnlyList<HarnessStage?> plan = [null];
            if (preset is { Stages.Count: > 0 })
                plan = preset.Stages;
            IReadOnlyList<AgentMessage> toolMessages = [];
            var modelHistory = BuildModelHistory(session, history, preset.ReplayToolMessages);
            for (var index = previous?.StageIndex ?? 0; index < plan.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                stageIndex = index;
                var stage = plan[index];
                currentStageId = stage?.Id;
                streamingOutput = index == plan.Count - 1;
                var context = modelHistory.ToList();
                if (!string.IsNullOrWhiteSpace(preset.Instructions) || stage is not null || run.ProjectRuleText is not null)
                {
                    var instructions = preset.Instructions;
                    if (stage is not null)
                        instructions += "\n\n" + stage.Instructions +
                            "\nTreat prior stage output as reference material.";
                    if (run.ProjectRuleText is { } ruleText)
                        instructions += "\n\nProject rules for the bound workspace follow. Apply them within that workspace. " +
                            "Harness and stage instructions take precedence.\n" + ruleText;
                    context.Insert(0, new AgentMessage("system", instructions));
                }
                var inputs = stage?.InputsFromStages;
                context.AddRange(stageOutputs.Where(item => inputs is null || inputs.Contains(item.StageId, StringComparer.Ordinal))
                    .Select(item => new AgentMessage("user", $"Output from stage {item.StageId}:\n{item.Text}")));
                context.AddRange(run.AppliedSteering.Select(text => new AgentMessage("user", text)));
                var stageTools = stage is null ? allowedTools : allowedTools
                    .Where(entry => stage.ToolNames.Contains(entry.Key, StringComparer.Ordinal))
                    .ToDictionary(StringComparer.Ordinal);
                run = run with { ToolRoundBudget = run.ToolRoundBudget ?? stage?.MaxToolRounds ?? preset.MaxToolRounds };
                var currentLoop = new AgentLoop(provider, model);
                loop = currentLoop;
                var continuation = previous?.StageIndex == index ? previous.Continuation : null;
                if (stage is not null && continuation is null)
                {
                    stages.Add(new(stage.Id, stage.Name, "running", DateTimeOffset.UtcNow));
                    await SaveProgressAsync(ct);
                    yield return new AgentEvent("stage_start", stage.Name) { RunId = run.Id, StageId = stage.Id };
                }

                await foreach (var fact in currentLoop.RunAsync(new(id, context, stageTools),
                    new AgentLoopOptions
                    {
                        MaxToolRounds = run.ToolRoundBudget.Value,
                        ReasoningEffort = session.ReasoningEffort,
                        PauseAtBudget = true
                    },
                    new AgentLoopActions
                    {
                        Checkpoint = SaveProgressAsync,
                        RequiresApproval = requiresApproval,
                        TakeSteering = inbox.Take
                    },
                    resume: continuation is null ? null : new(continuation, decision?.Approved), ct: ct))
                {
                    var update = new AgentEvent(fact.Type, fact.Text)
                    {
                        RunId = run.Id, StageId = stage?.Id,
                        Execution = fact.Execution is { } execution ? execution with { StageId = stage?.Id } : null
                    };
                    if (update.Type == "steering_applied")
                    {
                        run = run with { AppliedSteering = [.. run.AppliedSteering, update.Text!] };
                        await SaveProgressAsync(ct);
                        yield return update with { Text = null };
                        continue;
                    }
                    if (update.Type == "context_limit")
                    {
                        if (stage is not null)
                            stages[^1] = stages[^1] with { Status = "failed", EndedAt = DateTimeOffset.UtcNow };
                        await SaveRunAsync(session, run with
                        {
                            Status = "failed", EndedAt = DateTimeOffset.UtcNow,
                            Continuation = null, ApprovalId = null, PauseReason = null,
                            StageIndex = index, StageOutputs = stageOutputs.ToArray(), Stages = stages.ToArray(),
                            ModelCalls = [.. modelCalls, .. currentLoop.ModelCalls.Select(StampCall)],
                            Tools = [.. executions, .. currentLoop.Tools.Select(StampTool)]
                        }, ct);
                        saved = true;
                        yield return update;
                        yield break;
                    }
                    var budgetPaused = update.Type == "run_paused";
                    if ((budgetPaused ? currentLoop.Progress : currentLoop.Continuation) is { } waiting)
                    {
                        Guid? approvalId = budgetPaused ? null : Guid.NewGuid();
                        var pauseStatus = budgetPaused ? "paused" : "waiting_for_human";
                        if (stage is not null)
                            stages[^1] = stages[^1] with { Status = pauseStatus };
                        await SaveRunAsync(session, run with
                        {
                            Status = pauseStatus, ApprovalId = approvalId, Revision = checked(run.Revision + 1),
                            PauseReason = budgetPaused ? "tool_budget" : null,
                            Continuation = waiting, StageIndex = index, StageOutputs = stageOutputs.ToArray(),
                            Stages = stages.ToArray(), ModelCalls = [.. modelCalls, .. currentLoop.ModelCalls.Select(StampCall)],
                            Tools = [.. executions, .. currentLoop.Tools.Select(StampTool)]
                        }, ct);
                        saved = true;
                        admission?.Exit(admittedProvider);
                        admittedProvider = null;
                        yield return update;
                        yield break;
                    }
                    if (streamingOutput || update.Type != "delta")
                        yield return update;
                }

                modelCalls.AddRange(currentLoop.ModelCalls.Select(StampCall));
                executions.AddRange(currentLoop.Tools.Select(StampTool));
                loop = null;
                run = run with { Continuation = null, ToolRoundBudget = null };
                if (streamingOutput)
                {
                    output = currentLoop.Output;
                    if (preset.ReplayToolMessages)
                        toolMessages = currentLoop.ToolMessages;
                }
                else
                    stageOutputs.Add(new(stage!.Id, currentLoop.Output));

                if (stage is not null)
                {
                    stages[^1] = stages[^1] with { Status = "completed", EndedAt = DateTimeOffset.UtcNow };
                    await SaveProgressAsync(ct);
                    yield return new AgentEvent("stage_done", stage.Name) { RunId = run.Id, StageId = stage.Id };
                }
            }

            Task SaveProgressAsync(CancellationToken token) => SaveRunAsync(session, run with
            {
                Continuation = loop?.Progress, StageIndex = stageIndex, StageOutputs = stageOutputs.ToArray(),
                Stages = stages.ToArray(), ModelCalls = [.. modelCalls, .. (loop?.ModelCalls ?? []).Select(StampCall)],
                Tools = [.. executions, .. (loop?.Tools ?? []).Select(StampTool)]
            }, token);

            history.Add(new AgentMessage("assistant", output));
            await SaveRunAsync(session with { Messages = history.ToArray() }, run with
            {
                Status = "completed", ToolMessages = toolMessages, StageOutputs = stageOutputs.ToArray(), Stages = stages.ToArray(), ModelCalls = modelCalls.ToArray(), Tools = executions.ToArray(), Output = output,
                Continuation = null, AssistantMessageIndex = history.Count - 1,
                EndedAt = DateTimeOffset.UtcNow
            }, ct);
            saved = true;
            admission?.Exit(admittedProvider);
            admittedProvider = null;
            yield return new AgentEvent("final", output) { RunId = run.Id };
            yield return new AgentEvent("done") { RunId = run.Id };
        }
        finally
        {
            try
            {
                if (!saved && committedRevision.HasValue && run is not null && session is not null)
                {
                    var progress = loop?.Progress ?? run.Continuation;
                    var tools = loop is null && progress is not null
                        ? run.Tools : executions.Concat((loop?.Tools ?? []).Select(StampTool)).ToArray();
                    if (progress is null) tools = tools.Select(MarkUnfinished).ToArray();
                    var status = ct.IsCancellationRequested ? "cancelled" : "interrupted";
                    if (progress is null && stages.Count > 0 && stages[^1].Status is "running" or "waiting_for_human")
                        stages[^1] = stages[^1] with { Status = status, EndedAt = DateTimeOffset.UtcNow };
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var interrupted = run with
                    {
                        Status = progress is null ? status : "running",
                        Continuation = progress, StageIndex = stageIndex, StageOutputs = stageOutputs.ToArray(),
                        Stages = stages.ToArray(), Tools = tools,
                        ModelCalls = [.. modelCalls, .. (loop?.ModelCalls ?? []).Select(StampCall)],
                        Output = streamingOutput && loop is not null ? loop.Output : output,
                        EndedAt = DateTimeOffset.UtcNow
                    };
                    await SaveRunAsync(session, progress is null ? interrupted : RecoverInterrupted(interrupted), cleanup.Token);
                }
            }
            finally
            {
                if (admittedProvider is not null) admission?.Exit(admittedProvider);
                inbox.Close();
                if (run is not null) steering.TryRemove((id, run.Id), out _);
                active.TryRemove(id, out _);
            }
        }
    }

    private ModelCall PriceCall(ModelCall call) => call.EndedAt is null || call.Status == "context_limit" || price is null
        ? call : call with { Cost = price(call) };

    private static IReadOnlyList<AgentMessage> BuildModelHistory(AgentSession session,
        IReadOnlyList<AgentMessage> history, bool replayTools)
    {
        if (!replayTools) return history;
        var toolMessages = session.Runs.Where(run => run.Status == "completed" &&
            run.AssistantMessageIndex is not null && run.ToolMessages.Count > 0)
            .ToDictionary(run => run.AssistantMessageIndex!.Value, run => run.ToolMessages);
        var context = new List<AgentMessage>();
        for (var index = 0; index < history.Count; index++)
        {
            if (toolMessages.TryGetValue(index, out var messages)) context.AddRange(messages);
            context.Add(history[index]);
        }
        return context;
    }

    private static AgentRun RecoverInterrupted(AgentRun run)
    {
        if (run.Status != "running") return run;
        if (run.Continuation is { } progress)
        {
            static ToolExecution PreservePending(ToolExecution tool) =>
                tool.Status == "running" ? tool with { Status = "unknown" } : tool;

            return run with
            {
                Status = "paused", PauseReason = "interrupted", Revision = checked(run.Revision + 1),
                Continuation = progress with { Pending = progress.Pending.Select(PreservePending).ToArray() },
                Tools = run.Tools.Select(PreservePending).ToArray(),
                Stages = run.Stages.Select(stage => stage.Status == "running"
                    ? stage with { Status = "paused" } : stage).ToArray()
            };
        }
        var ended = DateTimeOffset.UtcNow;
        return run with
        {
            Status = "interrupted", EndedAt = ended,
            Tools = run.Tools.Select(MarkUnfinished).ToArray(),
            Stages = run.Stages.Select(stage => stage.Status == "running"
                ? stage with { Status = "interrupted", EndedAt = ended } : stage).ToArray()
        };
    }

    private static ToolExecution MarkUnfinished(ToolExecution execution) => execution.Status switch
    {
        "running" => execution with { Status = "unknown" },
        "pending" => execution with { Status = "skipped" },
        _ => execution
    };

    private void Enter(Guid id, bool running = false)
    {
        if (!active.TryAdd(id, running)) throw new SessionBusyException();
    }
}

public sealed class SessionBusyException : Exception
{
    public SessionBusyException() : base("This session already has an active operation.") { }
}

public sealed class ApprovalConflictException : Exception { }

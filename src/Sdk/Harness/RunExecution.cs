using System.Runtime.CompilerServices;
using MinGo.Agents.Core;
using static MinGo.Agents.Harness.RunRecovery;

namespace MinGo.Agents.Harness;

internal sealed class RunExecution(ISessionStore store, RuntimeRegistrations registrations,
    SessionOperations operations, HarnessOptions options, HarnessPipeline pipeline, string compositionIdentity)
{
    internal static int ResourceUsage(IEnumerable<ToolExecution> tools) => tools
        .Where(t => t.Call.Name == "read_skill_resource" && t.OriginalResult is not null && !t.OriginalIsError)
        .Sum(t => t.OriginalResult!.Length);

    public async IAsyncEnumerable<AgentEvent> ExecuteAsync(HarnessRunRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var (id, resumeId, prompt) = request;
        var decision = request.Decision;
        HumanInteraction? accepted = null;
        var revision = request.Revision;
        var invocationId = request.InvocationId;
        var taskId = request.TaskId;
        if (resumeId is null && request.Attachments.Count == 0) ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        using var operation = operations.Enter(id, running: true);
        string? admittedProvider = null;
        AgentSession? session = null;
        AgentRun? run = null;
        using var trace = AgentDiagnostics.Start(AgentOperation.Run, id);
        var traceStatus = "interrupted";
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
        var inbox = new SessionOperations.SteeringInbox();
        long? committedRevision = null;

        async Task SaveRunAsync(AgentSession snapshot, AgentRun updatedRun, CancellationToken token)
        {
            if (accepted is not null)
            {
                var consumed = updatedRun.Continuation?.Pending.FirstOrDefault()?.OperationId != accepted.OperationId ||
                    updatedRun.Status == "waiting_for_human";
                updatedRun = updatedRun with { Interactions = updatedRun.Interactions.Select(i =>
                    i.Id == accepted.Id ? i with { Receipt = i.Receipt! with { ResumeStatus = consumed ? "consumed" : "started" } } : i).ToArray() };
            }
            var committed = await store.CommitAsync(snapshot with
            {
                Runs = snapshot.Runs.Any(item => item.Id == updatedRun.Id)
                    ? snapshot.Runs.Select(item => item.Id == updatedRun.Id ? updatedRun : item).ToArray()
                    : [.. snapshot.Runs, updatedRun],
                UpdatedAt = DateTimeOffset.UtcNow
            }, committedRevision ?? snapshot.Revision, token);
            committedRevision = committed.Revision;
            traceStatus = updatedRun.Status;
        }

        try
        {
            session = await store.GetAsync(id, ct) ?? throw new KeyNotFoundException();
            if (session.Remote is not null) throw new RemoteSessionOperationException();
            if (request.TurnExecutionId is { } executionId && session.HasTurnExecution(executionId))
                throw new DuplicateTurnException();
            if (resumeId is null && request.ExpectedSessionRevision is { } expectedSession && session.Revision != expectedSession)
                throw new SessionRevisionConflictException(id, expectedSession, session.Revision);
            session = session with { Runs = session.Runs.Select(RecoverInterrupted).ToArray() };
            var paused = session.Runs.LastOrDefault(IsBlocking);
            if (resumeId is null && paused is not null) throw new SessionBusyException();
            AgentRun? previous = null;
            if (resumeId is not null)
            {
                previous = session.Runs.FirstOrDefault(item => item.Id == resumeId) ?? throw new KeyNotFoundException();
                if (previous.Workspace is { } bound && (bound.Id != session.WorkspaceId ||
                    bound.Id is { } workspace && options.WorkspaceIdentity?.Invoke(workspace) != bound.Identity))
                    throw new ApprovalConflictException();
                if (previous.Status == "needs_reconciliation") throw new ReconciliationConflictException();
                if (revision is { } expected)
                {
                    if (previous.Status != "paused" || previous.Revision != expected || previous.Continuation is null)
                        throw new ApprovalConflictException();
                    accepted = previous.Interactions.LastOrDefault(i => i.Receipt?.ResumeStatus is "accepted" or "started");
                    if (accepted is not null)
                    {
                        if (previous.Continuation.Pending.FirstOrDefault() is not { } frozen ||
                            frozen.OperationId != accepted.OperationId || frozen.ArgumentsHash != accepted.ArgumentsHash ||
                            ToolArguments.Hash(frozen.Call.Arguments) != accepted.ArgumentsHash) throw new ApprovalConflictException();
                        if (accepted.Kind == "approval")
                            decision = new(accepted.Id, accepted.Revision, accepted.Response!.Kind == "approve")
                                { OperationId = frozen.OperationId, ArgumentsHash = frozen.ArgumentsHash };
                    }
                }
                else
                {
                    var recorded = previous.Decisions.FirstOrDefault(item => item.Id == decision!.Id);
                    if (recorded is not null)
                    {
                        if (recorded != decision) throw new ApprovalConflictException();
                        if (previous.Status == "waiting_for_human")
                            yield return new AgentEvent(previous.ApprovalId is null ? "interaction_required" : "approval_required") { RunId = previous.Id };
                        else if (previous.Status == "paused")
                            yield return new AgentEvent("run_paused") { RunId = previous.Id };
                        else
                            yield return new AgentEvent("done") { RunId = previous.Id };
                        yield break;
                    }
                    if (previous.Status != "waiting_for_human" || previous.ApprovalId != decision!.Id ||
                        previous.Revision != decision.Revision || previous.Continuation is null)
                        throw new ApprovalConflictException();
                    var pendingDecision = previous.Continuation.Pending.FirstOrDefault();
                    if (pendingDecision is null || decision.OperationId is { } operationId && pendingDecision.OperationId != operationId ||
                        decision.ArgumentsHash is { } hash && pendingDecision.ArgumentsHash != hash)
                        throw new ApprovalConflictException();
                }
            }

            var input = previous?.Input ?? prompt!.Trim();
            var current = registrations.Catalog;
            if (!current.Models.TryGetValue(session.ModelId, out var model))
                throw new InvalidOperationException("The session model is no longer configured.");
            var registration = current.Providers[model.Provider];
            var provider = registration.Provider;
            ct.ThrowIfCancellationRequested();
            options.Admission?.Enter(model.Provider);
            admittedProvider = model.Provider;
            var history = session.Messages.ToList();
            var attachments = previous?.Attachments ?? request.Attachments;
            history.Add(new AgentMessage("user", input) { Attachments = attachments });
            var preset = HarnessPlan.Compile(session.Plan);
            if (previous?.PlanId is { } planId && planId != preset.Id ||
                previous?.PlanVersion is { } planVersion && planVersion != preset.Version)
                throw new InvalidOperationException("The run does not match the saved harness plan.");
            var initialIdentity = request.Skill is not null && session.WorkspaceId is { } selectedWorkspace
                ? options.WorkspaceIdentity?.Invoke(selectedWorkspace) : previous?.Workspace?.Identity;
            var allowedTools = registrations.ResolveTools(session, preset, options);
            var skill = SkillAccess.Resolve(session, request.Skill, previous, options, allowedTools);
            if (skill?.Resources is { Count: > 0 } resources && preset.Profile?.AllowSkillResources == true)
            {
                if (allowedTools.ContainsKey("read_skill_resource")) throw new InvalidOperationException("Reserved skill resource tool name.");
                var frozenResources = resources.ToDictionary(r => r.Path, StringComparer.Ordinal);
                const int resourceBudget = 16000;
                var resourceUsed = ResourceUsage(previous?.Tools ?? []);
                var expandedTools = allowedTools.ToDictionary(StringComparer.Ordinal);
                expandedTools.Add("read_skill_resource", new AgentTool(
                    new("read_skill_resource", "Read an authorized skill text resource by exact path. Maximum 4000 characters.",
                        System.Text.Json.JsonSerializer.SerializeToElement(new { type = "object", properties = new { path = new { type = "string" }, offset = new { type = "integer", minimum = 0 } }, required = new[] { "path" }, additionalProperties = false })),
                    (args, token) => {
                        token.ThrowIfCancellationRequested();
                        var path = args.GetProperty("path").GetString();
                        if (path is null || !frozenResources.TryGetValue(path, out var resource)) throw new ArgumentException("Resource unavailable.");
                        var offset = args.TryGetProperty("offset", out var value) ? value.GetInt32() : 0;
                        if (offset < 0 || offset > resource.Text.Length) throw new ArgumentOutOfRangeException(nameof(offset));
                        var length = Math.Min(4000, resource.Text.Length - offset);
                        if (length > resourceBudget - resourceUsed) throw new InvalidOperationException("Skill resource read budget exhausted.");
                        resourceUsed += length;
                        return ValueTask.FromResult(resource.Text.Substring(offset, length));
                    }));
                allowedTools = expandedTools;
            }
            string HashComposition(string approvalIdentity) => HarnessComposition.Hash(new
            {
                Pipeline = compositionIdentity, options.CompositionVersion,
                ToolPolicyVersion = 2,
                Approval = approvalIdentity,
                Workspace = HarnessCallbackIdentity.Apply(HarnessComposition.Describe(options.WorkspaceTools), options.CallbackIdentityAliases),
                General = HarnessCallbackIdentity.Apply(HarnessComposition.Describe(options.GeneralTools), options.CallbackIdentityAliases),
                Provider = new { registration.Id, registration.Revision },
                Plan = preset,
                Tools = allowedTools.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                    .Select(entry => new { entry.Key, entry.Value.Revision, entry.Value.Definition }).ToArray()
            });
            // Builder already binds every actual policy in Pipeline. Its SDK-owned combining
            // delegate needs a stable identity: raw IL tokens change when unrelated types are added.
            var compositionHash = HashComposition(options.BuilderApproval ? "harness-builder-policy-v1" : HarnessComposition.Describe(options.RequiresApproval));
            // Only a skill-bearing run binds the frozen content and host authorization.
            // The current catalog, file revisions and enablement apply to new loads only.
            if (skill is not null)
                compositionHash = HarnessComposition.Hash(new
                {
                    Base = compositionHash, Skill = skill,
                    Policy = HarnessCallbackIdentity.Apply(HarnessComposition.Describe(options.AllowSkill), options.CallbackIdentityAliases)
                });
            // Exact compatibility with the verified stage-4 Release delegate. All remaining
            // fields (including underlying host policies, components, tools and routes) must match.
            const string stage4Approval = "MinGo.Agents.Harness.HarnessBuilder+<>c__DisplayClass41_0:Boolean <Build>b__3(MinGo.Agents.Core.ToolCall):5214C5A88EB90649716EAA49A729906203AAB3B46220A6E847B3AB491CD1068F";
            var compatibleLegacy = skill is null && previous is not null && preset.Profile is null && options.BuilderApproval &&
                previous.CompositionHash == HashComposition(stage4Approval);
            if (previous is not null && previous.CompositionHash != compositionHash && !compatibleLegacy)
                throw new InvalidOperationException(previous.CompositionHash is null
                    ? "This legacy run has no composition identity and cannot be resumed safely. Its history remains available."
                    : "The run's execution composition has changed. Restore the original component versions before resuming.");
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
            if (accepted?.Kind == "question" && (!allowedTools.TryGetValue(accepted.ToolName, out var questionTool) ||
                questionTool.Execute != UserInput.Tool.Execute)) throw new ApprovalConflictException();
            if (decision?.Approved == true && previous?.Continuation is { Pending.Count: > 0 } pending &&
                !allowedTools.ContainsKey(pending.Pending[0].Call.Name))
                throw new ApprovalConflictException();

            AgentAttachment.Validate(attachments, provider!.InputModalities);
            provider = pipeline.Wrap(provider ?? throw new InvalidOperationException("The model provider is unavailable."));

            var rules = previous is null && session.WorkspaceId is { } ruleWorkspace
                ? options.WorkspaceRules?.Invoke(ruleWorkspace) : null;
            var workspaceIdentity = session.WorkspaceId is { } boundWorkspace && (previous is null || skill is not null)
                ? options.WorkspaceIdentity?.Invoke(boundWorkspace) : null;
            if (skill is not null && initialIdentity != workspaceIdentity)
                throw new SkillAccessException("skill_workspace_changed");
            run = previous is null ? new AgentRun(invocationId ?? Guid.NewGuid(), model.Id, input, DateTimeOffset.UtcNow, "running", [])
            {
                ProjectRuleSource = rules?.Source, ProjectRuleText = rules?.Text,
                SkillSnapshot = skill, Skill = skill?.Descriptor, TurnExecutionId = request.TurnExecutionId,
                Workspace = new(session.WorkspaceId, workspaceIdentity, session.Revision),
                Attachments = attachments,
                ContextLimits = ModelContextLimits.Resolve(session.ContextLimits, provider.ContextLimits),
                TaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim(),
                TraceId = trace.TraceId, PlanId = preset.Id, PlanVersion = preset.Version,
                CompositionHash = compositionHash
            } : previous with
            {
                Status = "running", ApprovalId = null, PauseReason = null, EndedAt = null,
                FailureCode = null,
                Revision = revision.HasValue ? checked(previous.Revision + 1) : previous.Revision,
                ToolRoundBudget = previous.PauseReason == "tool_budget"
                    ? checked(previous.ToolRoundBudget!.Value + 1) : previous.ToolRoundBudget,
                Interactions = previous.Interactions.Select(i => i.Id == decision?.Id && i.Status == "pending"
                    ? i with { Status = "resolved" } : i).ToArray(),
                Decisions = decision is null || previous.Decisions.Any(d => d.Id == decision.Id) ? previous.Decisions : [.. previous.Decisions, decision]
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
            trace.SetRunId(run.Id);
            session = session with { Revision = committedRevision!.Value,
                Runs = session.Runs.Where(item => item.Id != run.Id).Append(run).ToArray() };
            if (previous is null)
            {
                if (SessionContextManager.ShouldCompress(session, history[^1], preset, allowedTools, run))
                {
                    var manager = new SessionContextManager(store, registrations, options, pipeline);
                    yield return new AgentEvent("context_compression_start");
                    var compression = await manager.CompressAsync(session, "threshold", ct, trace.Context, run.Id);
                    session = compression.Session;
                    committedRevision = session.Revision;
                    history = session.Messages.ToList();
                    history.Add(new AgentMessage("user", input) { Attachments = attachments });
                    yield return new AgentEvent(compression.Error is null ? "context_compression_completed" : "context_compression_failed")
                        { ContextOperation = session.ContextOperations.Last() };
                    if (compression.Error is not null)
                    {
                        // Admission is durable before a summary can call the model. If that
                        // preflight fails normally, retain its independent evidence but do not
                        // publish an ordinary Run that never started.
                        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        session = await store.CommitAsync(session with { Runs = session.Runs.Where(item => item.Id != run.Id).ToArray() },
                            committedRevision, cleanup.Token);
                        committedRevision = session.Revision;
                        saved = true;
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(compression.Error).Throw();
                    }
                }
            }
            operations.Attach(id, run.Id, inbox);
            yield return new AgentEvent("run_start") { RunId = run.Id };
            if (accepted is not null) yield return new AgentEvent("interaction_resolved") { RunId = run.Id };
            if (run.ProjectRuleSource is not null)
                yield return new AgentEvent("project_rules", ProjectRules.PublicSource) { RunId = run.Id };
            IReadOnlyList<HarnessStage?> plan = [null];
            if (preset is { Stages.Count: > 0 })
                plan = preset.Stages;
            IReadOnlyList<AgentMessage> toolMessages = [];
            var modelHistory = HarnessContext.BuildHistory(session, history, preset.ReplayToolMessages);
            for (var index = previous?.StageIndex ?? 0; index < plan.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                stageIndex = index;
                var stage = plan[index];
                currentStageId = stage?.Id;
                streamingOutput = index == plan.Count - 1;
                var context = HarnessContext.ForStage(modelHistory, preset, stage, run, stageOutputs);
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

                var recorder = new ModelCallRecorder(options, id, run.Id, null, session.HarnessId, stage?.Id);
                await foreach (var fact in currentLoop.RunAsync(new(id, context, stageTools),
                    new AgentLoopOptions
                    {
                        MaxToolRounds = run.ToolRoundBudget.Value,
                        ReasoningEffort = session.ReasoningEffort,
                        ContextLimits = run.ContextLimits,
                        CurrentTurnStartIndex = Array.FindIndex(context.ToArray(), m => ReferenceEquals(m, modelHistory[^1])),
                        AllowHistoryTrimming = false,
                        PauseAtBudget = true,
                        RunId = run.Id, TraceParent = trace.Context, TraceStageIndex = index
                    },
                    new AgentLoopActions
                    {
                        RecordModelCall = recorder.RecordAsync,
                        Checkpoint = (snapshot, token) => SaveProgressAsync(token, snapshot),
                        RequiresApproval = options.RequiresApproval,
                        PrepareTool = (execution, tool, approved, checkpoint, token) => ToolPolicyInvocation.PrepareAsync(
                            execution, tool, approved, checkpoint, pipeline, id, run.Id, stage?.Id, options.RequiresApproval, token),
                        TakeSteering = inbox.Take
                    },
                    resume: continuation is null ? null : new(continuation, decision?.Approved)
                    { AnswerOperationId = accepted?.OperationId, Answers = accepted?.Response?.Answers, RejectionReason = accepted?.Response?.Reason }, ct: ct))
                {
                    var snapshot = currentLoop.Snapshot;
                    var update = new AgentEvent(fact.Type, fact.Text)
                    {
                        RunId = run.Id, StageId = stage?.Id,
                        Execution = fact.Execution is { } execution ? (execution with { StageId = stage?.Id }).ForPublicView() : null
                    };
                    if (update.Type == "steering_applied")
                    {
                        run = run with { AppliedSteering = [.. run.AppliedSteering, update.Text!] };
                        await SaveProgressAsync(ct);
                        yield return update with { Text = null };
                        continue;
                    }
                    if (update.Type == "reconciliation_required")
                    {
                        if (stage is not null) stages[^1] = stages[^1] with { Status = "needs_reconciliation" };
                        await SaveRunAsync(session, run with
                        {
                            Status = "needs_reconciliation", PauseReason = "unknown_tool_result", Revision = checked(run.Revision + 1),
                            Continuation = snapshot.Progress, StageIndex = index, StageOutputs = stageOutputs.ToArray(),
                            Stages = stages.ToArray(), ModelCalls = [.. modelCalls, .. snapshot.ModelCalls.Select(StampCall)],
                            Tools = [.. executions, .. snapshot.Tools.Select(StampTool)]
                        }, ct);
                        saved = true;
                        yield return update;
                        yield break;
                    }
                    if (update.Type == "context_limit")
                    {
                        if (skill is not null)
                            update = update with { Text = "技能和本轮内容超出可用输入预算。请压缩上下文、缩短输入或移除技能后重试。" };
                        if (stage is not null)
                            stages[^1] = stages[^1] with { Status = "failed", EndedAt = DateTimeOffset.UtcNow };
                        await SaveRunAsync(session, run with
                        {
                            Status = "failed", EndedAt = DateTimeOffset.UtcNow,
                            FailureCode = skill is null ? null : "skill_context_limit",
                            Continuation = null, ApprovalId = null, PauseReason = null,
                            StageIndex = index, StageOutputs = stageOutputs.ToArray(), Stages = stages.ToArray(),
                            ModelCalls = [.. modelCalls, .. snapshot.ModelCalls.Select(StampCall)],
                            Tools = [.. executions, .. snapshot.Tools.Select(StampTool)]
                        }, ct);
                        saved = true;
                        yield return update;
                        yield break;
                    }
                    var budgetPaused = update.Type == "run_paused";
                    if ((budgetPaused ? snapshot.Progress : snapshot.Continuation) is { } waiting)
                    {
                        var interactionId = Guid.NewGuid();
                        var asking = update.Type == "interaction_required";
                        Guid? approvalId = budgetPaused || asking ? null : interactionId;
                        if (!budgetPaused)
                        {
                            var tool = waiting.Pending[0];
                            var interaction = new HumanInteraction(interactionId, asking ? "question" : "approval",
                                checked(run.Revision + 1), tool.OperationId, tool.ArgumentsHash, tool.Call.Name,
                                DateTimeOffset.UtcNow, asking ? UserInput.Parse(tool.Call.Arguments) : null);
                            run = run with { Interactions = [.. run.Interactions, interaction] };
                        }
                        var pauseStatus = budgetPaused ? "paused" : "waiting_for_human";
                        if (stage is not null)
                            stages[^1] = stages[^1] with { Status = pauseStatus };
                        await SaveRunAsync(session, run with
                        {
                            Status = pauseStatus, ApprovalId = approvalId, Revision = checked(run.Revision + 1),
                            PauseReason = budgetPaused ? "tool_budget" : null,
                            Continuation = waiting, StageIndex = index, StageOutputs = stageOutputs.ToArray(),
                            Stages = stages.ToArray(), ModelCalls = [.. modelCalls, .. snapshot.ModelCalls.Select(StampCall)],
                            Tools = [.. executions, .. snapshot.Tools.Select(StampTool)]
                        }, ct);
                        saved = true;
                        options.Admission?.Exit(admittedProvider);
                        admittedProvider = null;
                        yield return update;
                        yield break;
                    }
                    if (streamingOutput || update.Type != "delta")
                        yield return update;
                }

                var completedLoop = currentLoop.Snapshot;
                modelCalls.AddRange(completedLoop.ModelCalls.Select(StampCall));
                executions.AddRange(completedLoop.Tools.Select(StampTool));
                loop = null;
                run = run with { Continuation = null, ToolRoundBudget = null };
                if (streamingOutput)
                {
                    output = completedLoop.Output;
                    if (preset.ReplayToolMessages)
                        toolMessages = completedLoop.ToolMessages;
                }
                else
                    stageOutputs.Add(new(stage!.Id, completedLoop.Output));

                if (stage is not null)
                {
                    stages[^1] = stages[^1] with { Status = "completed", EndedAt = DateTimeOffset.UtcNow };
                    await SaveProgressAsync(ct);
                    yield return new AgentEvent("stage_done", stage.Name) { RunId = run.Id, StageId = stage.Id };
                }
            }

            Task SaveProgressAsync(CancellationToken token, AgentLoopSnapshot? snapshot = null)
            {
                snapshot ??= loop?.Snapshot;
                return SaveRunAsync(session, run with
                {
                    Continuation = snapshot?.Progress, StageIndex = stageIndex, StageOutputs = stageOutputs.ToArray(),
                    Stages = stages.ToArray(), ModelCalls = [.. modelCalls, .. (snapshot?.ModelCalls ?? []).Select(StampCall)],
                    Tools = [.. executions, .. (snapshot?.Tools ?? []).Select(StampTool)]
                }, token);
            }

            history.Add(new AgentMessage("assistant", output));
            await SaveRunAsync(session with { Messages = history.ToArray() }, run with
            {
                Status = "completed", ToolMessages = toolMessages, StageOutputs = stageOutputs.ToArray(), Stages = stages.ToArray(), ModelCalls = modelCalls.ToArray(), Tools = executions.ToArray(), Output = output,
                Continuation = null, AssistantMessageIndex = history.Count - 1,
                EndedAt = DateTimeOffset.UtcNow
            }, ct);
            saved = true;
            options.Admission?.Exit(admittedProvider);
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
                    var snapshot = loop?.Snapshot;
                    var progress = snapshot?.Progress ?? run.Continuation;
                    var tools = loop is null && progress is not null
                        ? run.Tools : executions.Concat((snapshot?.Tools ?? []).Select(StampTool)).ToArray();
                    if (progress is null) tools = tools.Select(MarkUnfinished).ToArray();
                    var status = ct.IsCancellationRequested ? "cancelled" : "interrupted";
                    if (progress is null && stages.Count > 0 && stages[^1].Status is "running" or "waiting_for_human")
                        stages[^1] = stages[^1] with { Status = status, EndedAt = DateTimeOffset.UtcNow };
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var interrupted = run with
                    {
                        Status = progress is null ? status : "running",
                        FailureCode = snapshot?.FailureCode,
                        Continuation = progress, StageIndex = stageIndex, StageOutputs = stageOutputs.ToArray(),
                        Stages = stages.ToArray(), Tools = tools,
                        ModelCalls = [.. modelCalls, .. (snapshot?.ModelCalls ?? []).Select(StampCall)],
                        Output = streamingOutput && loop is not null ? snapshot!.Output : output,
                        EndedAt = DateTimeOffset.UtcNow
                    };
                    await SaveRunAsync(session, progress is null ? interrupted : RecoverInterrupted(interrupted), cleanup.Token);
                }
            }
            finally
            {
                trace.Complete(ct.IsCancellationRequested ? "cancelled" : loop?.Snapshot.Result?.Reason == AgentLoopEndReason.Failed
                    ? "failed" : traceStatus == "running" ? "interrupted" : traceStatus);
                if (admittedProvider is not null) options.Admission?.Exit(admittedProvider);
                inbox.Close();
                if (run is not null) operations.Detach(id, run.Id);
            }
        }
    }

    private ModelCall PriceCall(ModelCall call) => call.EndedAt is null || call.Status == "context_limit" || options.Price is null
        ? call : call with { Cost = options.Price(call) };

}

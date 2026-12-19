using System.Runtime.CompilerServices;
using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

/// <summary>Executes one harness stage: loop setup, event projection, stop transitions and stage completion.</summary>
internal sealed class StageExecutor(RunState state, RunJournal journal, HarnessOptions options,
    HarnessPipeline pipeline, IModelProvider provider, AgentModel model, HarnessDefinition preset,
    IReadOnlyList<AgentMessage> modelHistory, SessionOperations.SteeringInbox inbox,
    AgentDiagnostics.DiagnosticOperation trace)
{
    public bool Stopped { get; private set; }

    public int StageCount => preset.Stages.Count > 0 ? preset.Stages.Count : 1;

    private HarnessStage? StageAt(int index) => preset.Stages.Count > 0 ? preset.Stages[index] : null;

    public async IAsyncEnumerable<AgentEvent> ExecuteStageAsync(int index,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var stage = StageAt(index);
        state.StageIndex = index;
        state.CurrentStageId = stage?.Id;
        state.StreamingOutput = index == StageCount - 1;
        var run = state.Run!;
        var context = HarnessContext.ForStage(modelHistory, preset, stage, run, state.StageOutputs);
        var stageTools = stage is null ? state.AllowedTools! : state.AllowedTools!
            .Where(entry => stage.ToolNames.Contains(entry.Key, StringComparer.Ordinal))
            .ToDictionary(StringComparer.Ordinal);
        state.Run = run = run with { ToolRoundBudget = run.ToolRoundBudget ?? stage?.MaxToolRounds ?? preset.MaxToolRounds };
        var currentLoop = new AgentLoop(provider, model);
        state.Loop = currentLoop;
        var continuation = state.Previous?.StageIndex == index ? state.Previous.Continuation : null;
        if (stage is not null && continuation is null)
        {
            state.Stages.Add(new(stage.Id, stage.Name, "running", DateTimeOffset.UtcNow));
            await journal.SaveProgressAsync(ct);
            yield return new AgentEvent("stage_start", stage.Name) { RunId = run.Id, StageId = stage.Id };
        }

        var recorder = new ModelCallRecorder(options, state.Id, run.Id, null, state.Session!.HarnessId, stage?.Id);
        await foreach (var fact in currentLoop.RunAsync(new(state.Id, context, stageTools),
            new AgentLoopOptions
            {
                MaxToolRounds = run.ToolRoundBudget.Value,
                ReasoningEffort = state.Session.ReasoningEffort,
                ContextLimits = run.ContextLimits,
                CurrentTurnStartIndex = Array.FindIndex(context.ToArray(), m => ReferenceEquals(m, modelHistory[^1])),
                AllowHistoryTrimming = false,
                PauseAtBudget = true,
                RunId = run.Id, TraceParent = trace.Context, TraceStageIndex = index
            },
            new AgentLoopActions
            {
                RecordModelCall = recorder.RecordAsync,
                Checkpoint = (snapshot, token) => journal.SaveProgressAsync(token, snapshot),
                RequiresApproval = options.RequiresApproval,
                PrepareTool = (execution, tool, approved, checkpoint, token) => ToolPolicyInvocation.PrepareAsync(
                    execution, tool, approved, checkpoint, pipeline, state.Id, run.Id, stage?.Id, options.RequiresApproval, token),
                TakeSteering = inbox.Take
            },
            resume: continuation is null ? null : new(continuation, state.Decision?.Approved)
            {
                AnswerOperationId = state.Accepted?.OperationId, Answers = state.Accepted?.Response?.Answers,
                RejectionReason = state.Accepted?.Response?.Reason
            }, ct: ct))
        {
            var snapshot = currentLoop.Snapshot;
            var update = new AgentEvent(fact.Type, fact.Text)
            {
                RunId = run.Id, StageId = stage?.Id,
                Execution = fact.Execution is { } execution ? (execution with { StageId = stage?.Id }).ForPublicView() : null
            };
            if (update.Type == "steering_applied")
            {
                state.Run = state.Run! with { AppliedSteering = [.. state.Run!.AppliedSteering, update.Text!] };
                await journal.SaveProgressAsync(ct);
                yield return update with { Text = null };
                continue;
            }
            var outcome = RunStatusTransitions.OutcomeFor(update.Type);
            var current = state.Run!;
            if (outcome == RunLoopOutcome.NeedsReconciliation)
            {
                if (stage is not null) state.Stages[^1] = state.Stages[^1] with { Status = "needs_reconciliation" };
                await journal.SaveRunAsync(state.Session!, current with
                {
                    Status = "needs_reconciliation", PauseReason = "unknown_tool_result", Revision = checked(current.Revision + 1),
                    Continuation = snapshot.Progress, StageIndex = index, StageOutputs = state.StageOutputs.ToArray(),
                    Stages = state.Stages.ToArray(), ModelCalls = [.. state.ModelCalls, .. snapshot.ModelCalls.Select(journal.StampCall)],
                    Tools = [.. state.Executions, .. snapshot.Tools.Select(journal.StampTool)]
                }, ct);
                state.Saved = true;
                Stopped = true;
                yield return update;
                yield break;
            }
            if (outcome == RunLoopOutcome.ContextLimit)
            {
                if (state.Skill is not null)
                    update = update with { Text = "技能和本轮内容超出可用输入预算。请压缩上下文、缩短输入或移除技能后重试。" };
                if (stage is not null)
                    state.Stages[^1] = state.Stages[^1] with { Status = "failed", EndedAt = DateTimeOffset.UtcNow };
                await journal.SaveRunAsync(state.Session!, current with
                {
                    Status = "failed", EndedAt = DateTimeOffset.UtcNow,
                    FailureCode = RunStatusTransitions.FailureCodeForContextLimit(state.Skill is not null),
                    Continuation = null, ApprovalId = null, PauseReason = null,
                    StageIndex = index, StageOutputs = state.StageOutputs.ToArray(), Stages = state.Stages.ToArray(),
                    ModelCalls = [.. state.ModelCalls, .. snapshot.ModelCalls.Select(journal.StampCall)],
                    Tools = [.. state.Executions, .. snapshot.Tools.Select(journal.StampTool)]
                }, ct);
                state.Saved = true;
                Stopped = true;
                yield return update;
                yield break;
            }
            var transition = RunStatusTransitions.ForPause(current, snapshot, update.Type, Guid.NewGuid(), DateTimeOffset.UtcNow, fact.UserInput);
            if (transition is not null)
            {
                if (transition.Interaction is { } interaction)
                    state.Run = current = current with { Interactions = [.. current.Interactions, interaction] };
                if (stage is not null)
                    state.Stages[^1] = state.Stages[^1] with { Status = transition.Status };
                await journal.SaveRunAsync(state.Session!, current with
                {
                    Status = transition.Status, ApprovalId = transition.ApprovalId, Revision = checked(current.Revision + 1),
                    PauseReason = transition.PauseReason,
                    Continuation = transition.Continuation, StageIndex = index, StageOutputs = state.StageOutputs.ToArray(),
                    Stages = state.Stages.ToArray(), ModelCalls = [.. state.ModelCalls, .. snapshot.ModelCalls.Select(journal.StampCall)],
                    Tools = [.. state.Executions, .. snapshot.Tools.Select(journal.StampTool)]
                }, ct);
                state.Saved = true;
                if (state.AdmittedProvider is { } admitted) options.Admission?.Exit(admitted);
                state.AdmittedProvider = null;
                Stopped = true;
                yield return update;
                yield break;
            }
            if (state.StreamingOutput || update.Type != "delta")
                yield return update;
        }

        var completedLoop = currentLoop.Snapshot;
        state.ModelCalls.AddRange(completedLoop.ModelCalls.Select(journal.StampCall));
        state.Executions.AddRange(completedLoop.Tools.Select(journal.StampTool));
        state.Loop = null;
        state.Run = state.Run! with { Continuation = null, ToolRoundBudget = null };
        if (state.StreamingOutput)
        {
            state.Output = completedLoop.Output;
            if (preset.ReplayToolMessages)
                state.ToolMessages = completedLoop.ToolMessages;
        }
        else
            state.StageOutputs.Add(new(stage!.Id, completedLoop.Output));

        if (stage is not null)
        {
            state.Stages[^1] = state.Stages[^1] with { Status = "completed", EndedAt = DateTimeOffset.UtcNow };
            await journal.SaveProgressAsync(ct);
            yield return new AgentEvent("stage_done", stage.Name) { RunId = state.Run!.Id, StageId = stage.Id };
        }
    }
}

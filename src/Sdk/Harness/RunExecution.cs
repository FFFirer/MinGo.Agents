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
        if (request.RunId is null && request.Attachments.Count == 0) ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        var state = new RunState(request);
        using var operation = operations.Enter(state.Id, running: true);
        using var trace = AgentDiagnostics.Start(AgentOperation.Run, state.Id);
        var journal = new RunJournal(store, options, state);
        var inbox = new SessionOperations.SteeringInbox();
        try
        {
            if (await PrepareRunAsync(state, journal, trace, ct) is { } terminal)
            {
                yield return terminal;
                yield break;
            }
            if (state.Previous is null)
            {
                await foreach (var update in new CompressionTrigger(store, registrations, options, pipeline).RunAsync(state, trace, ct))
                    yield return update;
            }
            operations.Attach(state.Id, state.Run!.Id, inbox);
            yield return new AgentEvent("run_start") { RunId = state.Run.Id };
            if (state.Accepted is not null) yield return new AgentEvent("interaction_resolved") { RunId = state.Run.Id };
            if (state.Run.ProjectRuleSource is not null)
                yield return new AgentEvent("project_rules", ProjectRules.PublicSource) { RunId = state.Run.Id };

            var modelHistory = HarnessContext.BuildHistory(state.Session!, state.History, state.Preset!.ReplayToolMessages);
            var executor = new StageExecutor(state, journal, options, pipeline, state.Provider!, state.Model!,
                state.Preset, modelHistory, inbox, trace);
            for (var index = state.Previous?.StageIndex ?? 0; index < executor.StageCount; index++)
            {
                await foreach (var update in executor.ExecuteStageAsync(index, ct))
                {
                    yield return update;
                    if (executor.Stopped) yield break;
                }
                if (executor.Stopped) yield break;
            }

            state.History.Add(new AgentMessage("assistant", state.Output));
            await journal.SaveRunAsync(state.Session! with { Messages = state.History.ToArray() }, state.Run! with
            {
                Status = "completed", ToolMessages = state.ToolMessages, StageOutputs = state.StageOutputs.ToArray(),
                Stages = state.Stages.ToArray(), ModelCalls = state.ModelCalls.ToArray(), Tools = state.Executions.ToArray(),
                Output = state.Output, Continuation = null, AssistantMessageIndex = state.History.Count - 1,
                EndedAt = DateTimeOffset.UtcNow
            }, ct);
            state.Saved = true;
            if (state.AdmittedProvider is { } admitted) options.Admission?.Exit(admitted);
            state.AdmittedProvider = null;
            yield return new AgentEvent("final", state.Output) { RunId = state.Run!.Id };
            yield return new AgentEvent("done") { RunId = state.Run.Id };
        }
        finally
        {
            await CompleteAsync(state, journal, trace, inbox, ct);
        }
    }

    // Session load, resume validation, composition identity, run persistence and admission.
    private async Task<AgentEvent?> PrepareRunAsync(RunState state, RunJournal journal,
        AgentDiagnostics.DiagnosticOperation trace, CancellationToken ct)
    {
        var request = state.Request;
        var session = await RunResumeValidator.LoadSessionAsync(store, request, ct);
        state.Session = session;
        var resume = new RunResumeValidator(options).Validate(session, request);
        if (resume.TerminalEvent is { } terminal) return terminal;
        state.Accepted = resume.Accepted;
        state.Decision = resume.Decision;
        state.Previous = resume.Previous;
        var previous = resume.Previous;
        var decision = resume.Decision;

        var input = state.Input = previous?.Input ?? request.Prompt!.Trim();
        var current = registrations.Catalog;
        if (!current.Models.TryGetValue(session.ModelId, out var model))
            throw new InvalidOperationException("The session model is no longer configured.");
        var registration = current.Providers[model.Provider];
        var provider = registration.Provider;
        ct.ThrowIfCancellationRequested();
        options.Admission?.Enter(model.Provider);
        state.AdmittedProvider = model.Provider;
        var history = state.History = session.Messages.ToList();
        var attachments = state.Attachments = previous?.Attachments ?? request.Attachments;
        history.Add(new AgentMessage("user", input) { Attachments = attachments });
        var preset = state.Preset = HarnessPlan.Compile(session.Plan);
        if (previous?.PlanId is { } planId && planId != preset.Id ||
            previous?.PlanVersion is { } planVersion && planVersion != preset.Version)
            throw new InvalidOperationException("The run does not match the saved harness plan.");
        var initialIdentity = request.Skill is not null && session.WorkspaceId is { } selectedWorkspace
            ? options.WorkspaceIdentity?.Invoke(selectedWorkspace) : previous?.Workspace?.Identity;
        var allowedTools = registrations.ResolveTools(session, preset, options);
        var skill = state.Skill = SkillAccess.Resolve(session, request.Skill, previous, options, allowedTools);
        if (skill?.Resources is { Count: > 0 } resources && preset.Profile?.AllowSkillResources == true)
            allowedTools = ExpandSkillResources(allowedTools, previous, resources);
        state.AllowedTools = allowedTools;
        var compositionHash = RunResumeValidator.CompositionHash(options, compositionIdentity, previous, preset,
            registration, allowedTools, skill);
        if (registration.Resolver is { } routable)
        {
            var (binding, boundProvider) = routable.BindRoute(model.Name, session.Route, allowedTools.Count > 0,
                requireUnambiguous: previous is not null);
            provider = boundProvider;
            session = state.Session = session with { Route = binding };
        }
        else if (session.Route is not null)
        {
            throw new InvalidOperationException("The session's bound model route is unavailable.");
        }
        RunResumeValidator.ValidateToolIdentity(previous, decision, state.Accepted, allowedTools);

        AgentAttachment.Validate(attachments, provider!.InputModalities);
        provider = pipeline.Wrap(provider ?? throw new InvalidOperationException("The model provider is unavailable."));
        state.Provider = provider;
        state.Model = model;

        var rules = previous is null && session.WorkspaceId is { } ruleWorkspace
            ? options.WorkspaceRules?.Invoke(ruleWorkspace) : null;
        var workspaceIdentity = session.WorkspaceId is { } boundWorkspace && (previous is null || skill is not null)
            ? options.WorkspaceIdentity?.Invoke(boundWorkspace) : null;
        if (skill is not null && initialIdentity != workspaceIdentity)
            throw new SkillAccessException("skill_workspace_changed");
        var run = previous is null ? new AgentRun(request.InvocationId ?? Guid.NewGuid(), model.Id, input, DateTimeOffset.UtcNow, "running", [])
        {
            ProjectRuleSource = rules?.Source, ProjectRuleText = rules?.Text,
            SkillSnapshot = skill, Skill = skill?.Descriptor, TurnExecutionId = request.TurnExecutionId,
            Workspace = new(session.WorkspaceId, workspaceIdentity, session.Revision),
            Attachments = attachments,
            ContextLimits = ModelContextLimits.Resolve(session.ContextLimits, provider.ContextLimits),
            TaskId = string.IsNullOrWhiteSpace(request.TaskId) ? null : request.TaskId.Trim(),
            TraceId = trace.TraceId, PlanId = preset.Id, PlanVersion = preset.Version,
            CompositionHash = compositionHash
        } : previous with
        {
            Status = "running", ApprovalId = null, PauseReason = null, EndedAt = null,
            FailureCode = null, CompositionHash = compositionHash,
            Revision = request.Revision.HasValue ? checked(previous.Revision + 1) : previous.Revision,
            ToolRoundBudget = previous.PauseReason == "tool_budget"
                ? checked(previous.ToolRoundBudget!.Value + 1) : previous.ToolRoundBudget,
            Interactions = previous.Interactions.Select(i => i.Id == decision?.Id && i.Status == "pending"
                ? i with { Status = "resolved" } : i).ToArray(),
            Decisions = decision is null || previous.Decisions.Any(d => d.Id == decision.Id) ? previous.Decisions : [.. previous.Decisions, decision]
        };
        state.Run = run;
        if (previous is not null)
        {
            state.ModelCalls.AddRange(previous.ModelCalls);
            state.Executions.AddRange(previous.Tools.Take(previous.Tools.Count - previous.Continuation!.Pending.Count));
            state.Stages.AddRange(previous.Stages);
            if (state.Stages.Count > 0)
                state.Stages[^1] = state.Stages[^1] with { Status = "running" };
        }
        state.StageIndex = previous?.StageIndex ?? 0;
        state.StageOutputs.AddRange(previous?.StageOutputs ?? []);
        if (request.InvocationId is { } invocation)
        {
            if (session.Runs.Any(existing => existing.InvocationIds.Contains(invocation) ||
                (previous is null && existing.Id == invocation)))
                throw new ApprovalConflictException();
            run = state.Run = run with { InvocationIds = [.. run.InvocationIds, invocation] };
        }
        await journal.SaveRunAsync(session, run, ct);
        trace.SetRunId(run.Id);
        state.Session = session with
        {
            Revision = state.CommittedRevision!.Value,
            Runs = session.Runs.Where(item => item.Id != run.Id).Append(run).ToArray()
        };
        return null;
    }

    private static IReadOnlyDictionary<string, AgentTool> ExpandSkillResources(
        IReadOnlyDictionary<string, AgentTool> allowedTools, AgentRun? previous, IReadOnlyList<SkillResource> resources)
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
        return expandedTools;
    }

    private async Task CompleteAsync(RunState state, RunJournal journal, AgentDiagnostics.DiagnosticOperation trace,
        SessionOperations.SteeringInbox inbox, CancellationToken ct)
    {
        try
        {
            if (!state.Saved && state.CommittedRevision.HasValue && state.Run is not null && state.Session is not null)
            {
                var snapshot = state.Loop?.Snapshot;
                var progress = snapshot?.Progress ?? state.Run.Continuation;
                var tools = state.Loop is null && progress is not null
                    ? state.Run.Tools : state.Executions.Concat((snapshot?.Tools ?? []).Select(journal.StampTool)).ToArray();
                if (progress is null) tools = tools.Select(MarkUnfinished).ToArray();
                var status = RunStatusTransitions.CleanupStatus(ct.IsCancellationRequested, progress);
                if (progress is null && state.Stages.Count > 0 && state.Stages[^1].Status is "running" or "waiting_for_human")
                    state.Stages[^1] = state.Stages[^1] with { Status = status, EndedAt = DateTimeOffset.UtcNow };
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var interrupted = state.Run with
                {
                    Status = status,
                    FailureCode = snapshot?.FailureCode,
                    Continuation = progress, StageIndex = state.StageIndex, StageOutputs = state.StageOutputs.ToArray(),
                    Stages = state.Stages.ToArray(), Tools = tools,
                    ModelCalls = [.. state.ModelCalls, .. (snapshot?.ModelCalls ?? []).Select(journal.StampCall)],
                    Output = state.StreamingOutput && state.Loop is not null ? snapshot!.Output : state.Output,
                    EndedAt = DateTimeOffset.UtcNow
                };
                await journal.SaveRunAsync(state.Session, progress is null ? interrupted : RecoverInterrupted(interrupted), cleanup.Token);
            }
        }
        finally
        {
            trace.Complete(ct.IsCancellationRequested ? "cancelled" : state.Loop?.Snapshot.Result?.Reason == AgentLoopEndReason.Failed
                ? "failed" : state.TraceStatus == "running" ? "interrupted" : state.TraceStatus);
            if (state.AdmittedProvider is not null) options.Admission?.Exit(state.AdmittedProvider);
            inbox.Close();
            if (state.Run is not null) operations.Detach(state.Id, state.Run.Id);
        }
    }
}

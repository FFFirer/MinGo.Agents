using System.Text.Json;
using MinGo.Agents.Invocation;

namespace MinGo.Agents.Orchestration;

internal sealed class WorkflowTaskExecution
{
    private readonly IWorkflowStore store;
    private readonly WorkflowExecutionServices services;
    private readonly Dictionary<string, IWorkflowPlanProvider> plans;
    private readonly Dictionary<string, IWorkflowRouter> routers;
    private readonly Dictionary<string, IWorkflowResultPolicy> results;
    private readonly SemaphoreSlim gate = new(1);
    public WorkflowTaskExecution(IWorkflowStore store, WorkflowExecutionServices services)
    {
        this.store = store; this.services = services;
        plans = services.Plans.ToDictionary(item => Valid(item.Component).Id, StringComparer.Ordinal);
        routers = services.Routers.ToDictionary(item => Valid(item.Component).Id, StringComparer.Ordinal);
        results = services.Results.ToDictionary(item => Valid(item.Component).Id, StringComparer.Ordinal);
    }
    public async Task<WorkflowSnapshot> CreateAsync(WorkflowTaskRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Goal) || request.Goal.Length > 16000 || request.MaxCalls is < 1 or > 256 ||
            request.Steps is null || request.Steps.Count is < 1 or > 64 || !plans.TryGetValue(request.PlanProvider, out var provider))
            throw new ArgumentException("Invalid task goal, plan provider or invocation budget.");
        var generated = await provider.CreateAsync(Clone(request), ct);
        if (generated.Count is < 1 or > 64) throw new ArgumentException("Invalid generated plan size.");
        var ordered = WorkflowRunner.Order(Clone(generated.ToArray()));
        if (ordered.Length > request.MaxCalls) throw new ArgumentException("Plan exceeds its minimum invocation budget.");
        var agents = new Dictionary<string, WorkflowAgent>(StringComparer.Ordinal);
        foreach (var step in ordered)
        {
            if (!routers.ContainsKey(step.Router) || !results.ContainsKey(step.ResultPolicy) || step.Prompt.Length > 32000 ||
                step.Router == "supervisor" && step.SelectionFrom is null) throw new ArgumentException("Unknown component or invalid supervisor source.");
            var choices = Candidates(step);
            if (choices.Length == 0 || step.Router == "fixed" && choices.Length != 1) throw new ArgumentException("Declare the participant or supervisor candidates.");
            foreach (var agentId in choices)
                agents[agentId] = (await services.Agents.ResolveAsync(agentId, ct) ?? throw new ArgumentException("Unknown workflow Agent.")).Agent;
        }
        var task = new WorkflowTaskDefinition(request.Goal.Trim(), request.MaxCalls, provider.Component,
            ordered.Select(step => routers[step.Router].Component).Distinct().ToArray(), ordered.Select(step => results[step.ResultPolicy].Component).Distinct().ToArray(), agents.Values.ToArray());
        var snapshot = new WorkflowSnapshot(Guid.NewGuid(), ordered, ordered.Select(step => new WorkflowStepSnapshot(step.Id, null, "waiting")).ToArray())
        { Task = task, Result = new("running", "Plan frozen; no invocation dispatched.", []) };
        return await store.CommitAsync(snapshot, null, ct);
    }
    public async Task<WorkflowSnapshot?> AdvanceAsync(Guid id, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return await AdvanceCore(id, ct); }
        finally { gate.Release(); }
    }
    private async Task<WorkflowSnapshot?> AdvanceCore(Guid id, CancellationToken ct)
    {
        var snapshot = await store.GetAsync(id, ct);
        if (snapshot?.Task is null) return snapshot;
        if (snapshot.CancelRequested) return await CancelCore(snapshot, ct);
        ValidateVersions(snapshot.Task);
        foreach (var step in snapshot.Plan)
        {
            var saved = snapshot.Steps.Single(item => item.StepId == step.Id);
            if (saved.State is "completed" or "skipped" or "cancelled") continue;
            var fresh = false;
            if (saved.Request is null)
            {
                var dependencies = WorkflowRunner.Dependencies(step).Select(key => snapshot.Steps.Single(item => item.StepId == key)).ToArray();
                if (dependencies.Any(item => item.State is not ("completed" or "skipped"))) continue;
                if (dependencies.Any(item => item.State == "skipped") || step.RouteFrom is { } route &&
                    snapshot.Steps.Single(item => item.StepId == route).Invocation?.Output?.Trim() != step.RouteEquals)
                { snapshot = await Replace(snapshot, saved with { State = "skipped" }, ct); continue; }
                if (snapshot.CallsUsed >= snapshot.Task!.MaxCalls) return await Summarize(snapshot, "blocked", "Invocation budget exhausted.", ct);
                var candidates = Candidates(step).Select(key => snapshot.Task.Agents.Single(agent => agent.Id == key)).ToArray();
                var router = routers[step.Router];
                var choice = await router.SelectAsync(new(snapshot.Task.Goal, step, snapshot.Steps, candidates), ct);
                var selected = candidates.SingleOrDefault(agent => agent.Id == choice.AgentId) ?? throw new WorkflowTaskConflictException();
                if (string.IsNullOrWhiteSpace(choice.Reason) || choice.Reason.Length > 4000) throw new ArgumentException("A bounded route reason is required.");
                _ = await Resolve(selected, ct);
                var prompt = step.InputFrom is { } source ? step.Prompt.Replace("{output}", snapshot.Steps.Single(item => item.StepId == source).Invocation?.Output ?? "", StringComparison.Ordinal) : step.Prompt;
                if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 32000) throw new ArgumentException("Invalid mapped prompt.");
                saved = saved with { Selection = new(selected, router.Component, choice.Reason), State = "issued",
                    Request = new(selected.SessionId, Guid.NewGuid(), prompt) { TaskId = TaskId(snapshot, step.Id) } };
                snapshot = await Replace(snapshot with { CallsUsed = snapshot.CallsUsed + 1 }, saved, ct);
                fresh = true;
            }
            var participant = await Resolve(saved.Selection!.Agent, ct);
            var status = await Observe(participant, saved.Request!, fresh, false, ct);
            saved = await Project(snapshot, step, saved, status, ct);
            snapshot = await Replace(snapshot, saved, ct);
            if (saved.State != "completed") break;
        }
        return await Summarize(snapshot, null, null, ct);
    }

    public async Task<WorkflowSnapshot?> ActAsync(Guid id, WorkflowTaskAction action, CancellationToken ct)
    {
        if (action is null || action.Id == Guid.Empty) throw new ArgumentException("An action ID is required.");
        await gate.WaitAsync(ct);
        try
        {
            var snapshot = await store.GetAsync(id, ct);
            if (snapshot is null) return null;
            if (snapshot.Task is null) throw new ArgumentException("Legacy workflows do not have task actions.");
            var duplicate = snapshot.Actions.FirstOrDefault(item => item.Action.Id == action.Id);
            if (duplicate is not null)
            { if (duplicate.Action != action) throw new WorkflowTaskConflictException(); return snapshot; }
            if (snapshot.Revision != action.Revision) throw new WorkflowRevisionConflictException(id);
            if (action.Kind != "cancel") ValidateVersions(snapshot.Task);
            if (snapshot.Result?.State is "completed" or "cancelled" || snapshot.CancelRequested) throw new WorkflowTaskConflictException();
            var actions = snapshot.Actions.Append(new WorkflowActionRecord(action, DateTimeOffset.UtcNow)).ToArray();
            if (action.Kind == "cancel")
            {
                snapshot = await Save(snapshot with { Actions = actions, CancelRequested = true,
                    Steps = snapshot.Steps.Select(step => step.Request is null ? step with { State = "cancelled" } : step).ToArray() }, ct);
                return await CancelCore(snapshot, ct);
            }
            var saved = snapshot.Steps.SingleOrDefault(item => item.StepId == action.StepId) ?? throw new ArgumentException("Unknown step.");
            var plan = snapshot.Plan.Single(item => item.Id == saved.StepId);
            if (saved.Request is null || saved.Selection is null || snapshot.CallsUsed >= snapshot.Task.MaxCalls) throw new WorkflowTaskConflictException();
            var participant = await Resolve(saved.Selection.Agent, ct);
            var previous = saved.Invocation;
            InvocationRequest request;
            if (action.Kind == "input")
            {
                if (saved.Result?.State is not ("waiting_for_user" or "waiting_external" or "blocked") || previous?.State != "completed" ||
                    string.IsNullOrWhiteSpace(action.Input) || action.Input.Length > 16000) throw new WorkflowTaskConflictException();
                var prompt = saved.Request.Prompt + "\n\nUser/external follow-up:\n" + action.Input;
                if (prompt.Length > 32000) throw new ArgumentException("Follow-up exceeds prompt limit.");
                request = new(saved.Request.SessionId, action.Id, prompt) { TaskId = saved.Request.TaskId };
            }
            else
            {
                if (previous?.RunId is not { } runId || action.InvocationRevision is null || action.InvocationRevision != previous.Revision) throw new WorkflowTaskConflictException();
                var caps = participant.Agent.Capabilities;
                if (!(action.Kind == "resume" && previous.State == "paused" && caps.Resume ||
                    action.Kind == "decision" && previous.State == "waiting_for_human" && caps.Approval && previous.Approval?.Id == action.DecisionId && action.Approved is not null ||
                    action.Kind == "reconcile" && previous.State == "needs_reconciliation" && caps.Reconciliation && action.Outcome is "completed" or "not_applied" && !string.IsNullOrWhiteSpace(action.Evidence)))
                    throw new WorkflowTaskConflictException();
                if (action.Evidence?.Length > 8000 || action.Output?.Length > 32000) throw new ArgumentException("Evidence exceeds limit.");
                request = new(saved.Request.SessionId, action.Id, RunId: runId, Revision: action.InvocationRevision)
                {
                    TaskId = saved.Request.TaskId,
                    Decision = action.Kind == "decision" ? new(action.DecisionId!.Value, action.Approved!.Value) : null,
                    Reconciliation = action.Kind == "reconcile" ? new(action.Id, action.Outcome!, action.Evidence!, action.Output) : null
                };
            }
            saved = saved with { Request = request, State = "issued", Invocation = null, Result = null,
                Attempts = [.. saved.Attempts, new(saved.Request, saved.Invocation, saved.Result)] };
            snapshot = await Replace(snapshot with { Actions = actions, CallsUsed = snapshot.CallsUsed + 1 }, saved, ct);
            var status = await Observe(participant, request, true, false, ct);
            snapshot = await Replace(snapshot, await Project(snapshot, plan, saved, status, ct), ct);
            return await Summarize(snapshot, null, null, ct);
        }
        finally { gate.Release(); }
    }

    private async Task<WorkflowSnapshot> CancelCore(WorkflowSnapshot snapshot, CancellationToken ct)
    {
        foreach (var saved in snapshot.Steps.Where(step => step.Request is not null && step.State is not ("completed" or "skipped" or "cancelled" or "failed")))
        {
            var participant = await Resolve(saved.Selection!.Agent, ct);
            var issueCancel = !saved.CancelAttempted && participant.Agent.Capabilities.Cancel;
            var value = saved;
            if (issueCancel) { value = saved with { CancelAttempted = true }; snapshot = await Replace(snapshot, value, ct); }
            var status = await Observe(participant, saved.Request!, false, issueCancel, ct);
            var settled = status.State is "completed" or "failed" or "cancelled" or "error" or "rejected";
            value = value with { Invocation = status, State = settled ? "cancelled" : "pending_confirmation",
                Result = settled ? new("cancelled", "Task cancellation settled; participant ended as " + status.State + ".", [])
                    : new("waiting_external", "Cancellation requires a confirmed remote/local outcome.", []) };
            snapshot = await Replace(snapshot, value, ct);
        }
        var pending = snapshot.Steps.Any(step => step.Request is not null && step.State is not ("completed" or "skipped" or "failed" or "cancelled"));
        return await Summarize(snapshot, pending ? "waiting_external" : "cancelled", pending ? "Cancellation is not yet confirmed; query or reconcile the participant session." : "Task cancelled; completed steps were retained.", ct);
    }
    private async Task<WorkflowStepSnapshot> Project(WorkflowSnapshot snapshot, WorkflowStep step, WorkflowStepSnapshot saved, InvocationStatus status, CancellationToken ct)
    {
        status = status with { RunId = status.RunId ?? saved.Invocation?.RunId, Revision = status.Revision ?? saved.Invocation?.Revision };
        if (status.InvocationId != saved.Request!.InvocationId || status.RunId == Guid.Empty || status.Revision < 0 ||
            saved.Request.RunId is { } requested && status.RunId is { } actual && requested != actual ||
            saved.Invocation?.RunId is { } known && status.RunId is { } reported && reported != known) throw new WorkflowTaskConflictException();
        if (status.State != "completed") return saved with { Invocation = status, State = status.State,
            Result = new(status.State is "failed" or "error" or "rejected" ? "blocked" : "waiting_external", "Invocation is " + status.State + "; task completion is unconfirmed.", []) };
        var policy = results[step.ResultPolicy];
        var result = await policy.EvaluateAsync(new(snapshot.Task!.Goal, step, status), ct);
        if (result.State is not ("completed" or "waiting_for_user" or "waiting_external" or "blocked") || result.Summary?.Length > 16000 || result.Evidence is null || result.Evidence.Count > 128 ||
            result.Evidence.Any(evidence => evidence is null || evidence.RunId != status.RunId || evidence.Kind is not ("tool" or "artifact") || string.IsNullOrWhiteSpace(evidence.Id) ||
                string.IsNullOrWhiteSpace(evidence.Reference) || evidence.Reference.Length > 4000 || evidence.Description is null || evidence.Description.Length > 4000)) throw new WorkflowTaskConflictException();
        if (result.State == "completed" && (policy is DeclaredTaskResultPolicy or ExecutionEvidencePolicy) &&
            (result.Evidence.Count == 0 || result.Evidence.Any(evidence => status.Evidence?.Contains(evidence) != true)))
            result = new("blocked", "Completion has no matching execution/delivery evidence for this Run.", []);
        return saved with { Invocation = status, State = result.State, Result = result };
    }
    private async Task<InvocationStatus> Observe(WorkflowParticipant participant, InvocationRequest request, bool fresh, bool cancel, CancellationToken ct)
    {
        InvocationStatus? status = null;
        try
        {
            if (cancel) status = await participant.Invocation.CancelAsync(request.SessionId, request.InvocationId, ct);
            else if (!fresh) status = participant.Agent.Capabilities.Query ? await participant.Invocation.QueryAsync(request.SessionId, request.InvocationId, ct) : null;
            else if (request.Decision is not null) status = await participant.Invocation.DecideAsync(request, ct);
            else if (request.Reconciliation is not null) status = await participant.Invocation.ReconcileAsync(request, ct);
            else if (request.RunId is not null) status = await participant.Invocation.ResumeAsync(request, ct);
            else status = await participant.Invocation.SubmitAsync(request, ct);
        }
        catch (Exception error) when (error is HttpRequestException or TimeoutException || error is OperationCanceledException && !ct.IsCancellationRequested) { }
        return status ?? new(request.InvocationId, request.RunId, "pending_confirmation", request.Revision);
    }
    private async Task<WorkflowParticipant> Resolve(WorkflowAgent frozen, CancellationToken ct)
    {
        var current = await services.Agents.ResolveAsync(frozen.Id, ct) ?? throw new WorkflowTaskConflictException();
        if (current.Agent with { Name = frozen.Name } != frozen) throw new WorkflowTaskConflictException();
        return current;
    }
    private void ValidateVersions(WorkflowTaskDefinition task)
    {
        foreach (var component in task.Routers) if (!routers.TryGetValue(component.Id, out var router) || router.Component != component) throw new WorkflowTaskConflictException();
        foreach (var component in task.ResultPolicies) if (!results.TryGetValue(component.Id, out var policy) || policy.Component != component) throw new WorkflowTaskConflictException();
        // The plan provider is never needed again; only the already frozen plan is executed.
    }
    private Task<WorkflowSnapshot> Summarize(WorkflowSnapshot snapshot, string? state, string? summary, CancellationToken ct)
    {
        var evidence = snapshot.Steps.Where(step => step.State == "completed").SelectMany(step => step.Result?.Evidence ?? []).Distinct().ToArray();
        state ??= snapshot.Steps.All(step => step.State is "completed" or "skipped") ? evidence.Length > 0 ? "completed" : "blocked"
            : snapshot.Steps.Any(step => step.State == "waiting_for_user") ? "waiting_for_user"
            : snapshot.Steps.Any(step => step.State is "blocked" or "failed" or "error" or "rejected") ? "blocked"
            : snapshot.Steps.Any(step => step.Request is not null && step.State != "completed") ? "waiting_external" : "running";
        summary ??= state == "completed" ? "The configured task rules and relevant evidence are satisfied."
            : state == "blocked" ? "Task delivery is not proven; inspect the step result and evidence." : "Task requires further work or input.";
        return Save(snapshot with { Result = new(state, summary, evidence) }, ct);
    }
    private async Task<WorkflowSnapshot> Save(WorkflowSnapshot snapshot, CancellationToken ct)
    {
        var current = await store.GetAsync(snapshot.Id, ct);
        if (current?.Revision != snapshot.Revision) throw new WorkflowRevisionConflictException(snapshot.Id);
        return JsonSerializer.Serialize(current) == JsonSerializer.Serialize(snapshot) ? current : await store.CommitAsync(snapshot, snapshot.Revision, ct);
    }
    private Task<WorkflowSnapshot> Replace(WorkflowSnapshot snapshot, WorkflowStepSnapshot step, CancellationToken ct) =>
        Save(snapshot with { Steps = snapshot.Steps.Select(item => item.StepId == step.StepId ? step : item).ToArray() }, ct);
    private static string[] Candidates(WorkflowStep step) => step.Candidates.Length > 0 ? step.Candidates.Distinct(StringComparer.Ordinal).ToArray()
        : step.AgentId is { } id ? [id] : step.SessionId != Guid.Empty ? [step.SessionId.ToString("D")] : [];
    private static string TaskId(WorkflowSnapshot snapshot, string step) => $"workflow/{snapshot.Id:D}/{step}";
    private static WorkflowComponent Valid(WorkflowComponent value) => string.IsNullOrWhiteSpace(value.Id) || string.IsNullOrWhiteSpace(value.Version)
        ? throw new ArgumentException("Versioned component identity is required.") : value;
    private static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;
}

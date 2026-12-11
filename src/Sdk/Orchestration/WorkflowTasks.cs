using MinGo.Agents.Invocation;

namespace MinGo.Agents.Orchestration;

public sealed record WorkflowComponent(string Id, string Version);
public sealed record WorkflowAgent(string Id, string Name, string Kind, string Version, string Identity, Guid SessionId, InvocationCapabilities Capabilities);
public sealed record WorkflowParticipant(WorkflowAgent Agent, IAgentInvocation Invocation);
public interface IWorkflowAgentCatalog
{
    Task<WorkflowParticipant?> ResolveAsync(string id, CancellationToken ct);
}
public sealed record WorkflowTaskRequest(string Goal, IReadOnlyList<WorkflowStep> Steps)
{
    public string PlanProvider { get; init; } = "manual";
    public int MaxCalls { get; init; } = 16;
}
public sealed record WorkflowDelegation(string Goal, string AgentId, string Prompt, int MaxCalls = 4, string ResultPolicy = "task");
public interface IWorkflowPlanProvider
{
    WorkflowComponent Component { get; }
    ValueTask<IReadOnlyList<WorkflowStep>> CreateAsync(WorkflowTaskRequest request, CancellationToken ct);
}
public sealed record WorkflowRouteContext(string Goal, WorkflowStep Step, IReadOnlyList<WorkflowStepSnapshot> Previous,
    IReadOnlyList<WorkflowAgent> Candidates);
public sealed record WorkflowRouteChoice(string AgentId, string Reason);
public interface IWorkflowRouter
{
    WorkflowComponent Component { get; }
    ValueTask<WorkflowRouteChoice> SelectAsync(WorkflowRouteContext context, CancellationToken ct);
}
public sealed record WorkflowResultContext(string Goal, WorkflowStep Step, InvocationStatus Invocation);
public interface IWorkflowResultPolicy
{
    WorkflowComponent Component { get; }
    ValueTask<InvocationTaskResult> EvaluateAsync(WorkflowResultContext context, CancellationToken ct);
}
public sealed record WorkflowTaskDefinition(string Goal, int MaxCalls, WorkflowComponent PlanProvider,
    IReadOnlyList<WorkflowComponent> Routers, IReadOnlyList<WorkflowComponent> ResultPolicies,
    IReadOnlyList<WorkflowAgent> Agents);
public sealed record WorkflowSelection(WorkflowAgent Agent, WorkflowComponent Router, string Reason);
public sealed record WorkflowTaskAction(Guid Id, long Revision, string Kind, string? StepId = null, int? InvocationRevision = null,
    string? Input = null, Guid? DecisionId = null, bool? Approved = null, string? Outcome = null, string? Evidence = null, string? Output = null);
public sealed record WorkflowActionRecord(WorkflowTaskAction Action, DateTimeOffset RecordedAt);
public sealed class WorkflowTaskConflictException() : InvalidOperationException("Workflow action, component or participant identity changed.");

public sealed class WorkflowExecutionServices
{
    public required IWorkflowAgentCatalog Agents { get; init; }
    public IReadOnlyList<IWorkflowPlanProvider> Plans { get; init; } = [new ManualWorkflowPlan(), new SequentialWorkflowPlan()];
    public IReadOnlyList<IWorkflowRouter> Routers { get; init; } = [new FixedWorkflowRouter(), new SupervisorWorkflowRouter()];
    public IReadOnlyList<IWorkflowResultPolicy> Results { get; init; } = [new DeclaredTaskResultPolicy(), new ExecutionEvidencePolicy(), new RoutingResponsePolicy()];
}

public sealed class ManualWorkflowPlan : IWorkflowPlanProvider
{
    public WorkflowComponent Component { get; } = new("manual", "1");
    public ValueTask<IReadOnlyList<WorkflowStep>> CreateAsync(WorkflowTaskRequest request, CancellationToken ct) => ValueTask.FromResult(request.Steps);
}
public sealed class SequentialWorkflowPlan : IWorkflowPlanProvider
{
    public WorkflowComponent Component { get; } = new("sequential", "1");
    public ValueTask<IReadOnlyList<WorkflowStep>> CreateAsync(WorkflowTaskRequest request, CancellationToken ct) =>
        ValueTask.FromResult<IReadOnlyList<WorkflowStep>>(request.Steps.Select((step, index) => step with
        { DependsOn = (step.DependsOn ?? []).Concat(index == 0 ? [] : new[] { request.Steps[index - 1].Id }).Distinct(StringComparer.Ordinal).ToArray() }).ToArray());
}
public sealed class FixedWorkflowRouter : IWorkflowRouter
{
    public WorkflowComponent Component { get; } = new("fixed", "1");
    public ValueTask<WorkflowRouteChoice> SelectAsync(WorkflowRouteContext context, CancellationToken ct) =>
        ValueTask.FromResult(new WorkflowRouteChoice(context.Candidates.Single().Id, "Explicit participant"));
}
public sealed class SupervisorWorkflowRouter : IWorkflowRouter
{
    public WorkflowComponent Component { get; } = new("supervisor", "1");
    public ValueTask<WorkflowRouteChoice> SelectAsync(WorkflowRouteContext context, CancellationToken ct)
    {
        var output = context.Previous.FirstOrDefault(step => step.StepId == context.Step.SelectionFrom)?.Invocation?.Output?.Trim();
        var candidate = context.Candidates.SingleOrDefault(agent => agent.Id == output)
            ?? throw new ArgumentException("Supervisor must select one declared candidate by exact agent ID.");
        return ValueTask.FromResult(new WorkflowRouteChoice(candidate.Id, "Frozen supervisor output from " + context.Step.SelectionFrom));
    }
}
public sealed class DeclaredTaskResultPolicy : IWorkflowResultPolicy
{
    public WorkflowComponent Component { get; } = new("task", "1");
    public ValueTask<InvocationTaskResult> EvaluateAsync(WorkflowResultContext context, CancellationToken ct) =>
        ValueTask.FromResult(context.Invocation.TaskResult ?? new("blocked", "Agent ended its answer without declaring a task result.", []));
}
/// <summary>Explicit execution-only completion rule; not a universal proof that an arbitrary user goal was achieved.</summary>
public sealed class ExecutionEvidencePolicy : IWorkflowResultPolicy
{
    public WorkflowComponent Component { get; } = new("execution", "1");
    public ValueTask<InvocationTaskResult> EvaluateAsync(WorkflowResultContext context, CancellationToken ct) => ValueTask.FromResult(
        context.Invocation.Evidence is { Count: > 0 } evidence ? new InvocationTaskResult("completed", "Execution evidence requirement satisfied.", evidence)
            : new("blocked", "No execution evidence was reported.", []));
}
public sealed class RoutingResponsePolicy : IWorkflowResultPolicy
{
    public WorkflowComponent Component { get; } = new("response", "1");
    public ValueTask<InvocationTaskResult> EvaluateAsync(WorkflowResultContext context, CancellationToken ct) =>
        ValueTask.FromResult(new InvocationTaskResult("completed", "Routing/analysis response only; no task delivery claim.", []));
}

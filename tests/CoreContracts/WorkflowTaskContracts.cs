using MinGo.Agents.Invocation;
using MinGo.Agents.Orchestration;

internal static class WorkflowTaskContracts
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }
    public static async Task VerifyAsync()
    {
        var root = Directory.CreateTempSubdirectory("mingo-task-").FullName;
        try
        {
            foreach (var backend in new[] { "memory", "file" })
            {
                var path = Path.Combine(root, backend); var memory = new InMemoryWorkflowStore();
                IWorkflowStore Open() => backend == "memory" ? memory : new FileWorkflowStore(path);
                var catalog = new Catalog(); var planner = new Planner(); var router = new Router();
                var services = new WorkflowExecutionServices { Agents = catalog, Plans = [planner, new ManualWorkflowPlan(), new SequentialWorkflowPlan()],
                    Routers = [router, new FixedWorkflowRouter(), new SupervisorWorkflowRouter()] };
                WorkflowRunner Runner(IWorkflowStore? store = null, WorkflowExecutionServices? options = null) => new(store ?? Open(), catalog.Local, options ?? services);
                WorkflowStep Step(string id, string actor = "local", string prompt = "work", string policy = "task") =>
                    new(id, Guid.Empty, prompt) { AgentId = actor, ResultPolicy = policy };

                await Reject<ArgumentException>(() => Runner().CreateTaskAsync(new("goal", [Step("a") with { DependsOn = ["b"] }, Step("b") with { DependsOn = ["a"] }])));
                await Reject<ArgumentException>(() => Runner().CreateTaskAsync(new("goal", [Step("missing", "unknown")])));
                await Reject<ArgumentException>(() => Runner().CreateTaskAsync(new("goal", [Step("a"), Step("b")]) { MaxCalls = 1 }));
                Check(catalog.All.Sum(item => item.Submissions) == 0, "Invalid plan dispatched.");

                catalog.Supervisor.Mode = "route"; catalog.Remote.Mode = "lost"; router.Choice = "remote";
                var original = new[] { Step("route", "supervisor", "choose", "response"),
                    Step("delivery") with { AgentId = null, Candidates = ["local", "remote"], Router = "count", SelectionFrom = "route", InputFrom = "route", Prompt = "Handle {output}" } };
                var snapshot = await Runner().CreateTaskAsync(new("mixed delivery", original) { PlanProvider = "spy" });
                original[1].Candidates[0] = "poison"; original[1] = original[1] with { Prompt = "changed" };
                var pending = (await Runner().AdvanceAsync(snapshot.Id))!;
                Check(pending.Steps[0].State == "completed" && pending.Steps[1].State == "pending_confirmation", "Lost response was not gated.");
                Check(pending.Steps[1].Selection!.Agent.Id == "remote" && pending.Steps[1].Request!.Prompt == "Handle remote", "Plan or routing not frozen.");
                var selectedRequest = pending.Steps[1].Request; var effects = catalog.Remote.Effects; var submits = catalog.Remote.Submissions;
                router.Choice = "local";
                router.Version = "2";
                await Reject<WorkflowTaskConflictException>(() => Runner().AdvanceAsync(snapshot.Id));
                router.Version = "1";
                var changedPolicy = new WorkflowExecutionServices { Agents = catalog, Routers = services.Routers,
                    Results = [new ChangedPolicy(), new ExecutionEvidencePolicy(), new RoutingResponsePolicy()] };
                await Reject<WorkflowTaskConflictException>(() => Runner(options: changedPolicy).AdvanceAsync(snapshot.Id));
                var noPlanner = new WorkflowExecutionServices { Agents = catalog, Plans = [], Routers = services.Routers };
                var completed = (await Runner(options: noPlanner).AdvanceAsync(snapshot.Id))!;
                Check(completed.Result!.State == "completed" && completed.Steps[1].Request == selectedRequest && catalog.Remote.Effects == effects &&
                    catalog.Remote.Submissions == submits && planner.Calls == 1 && router.Calls == 1, "Restart replanned, rerouted or repeated a completed invocation.");
                Check(completed.Result.Evidence.All(proof => proof.RunId == completed.Steps[1].Invocation!.RunId), "Evidence ownership changed.");
                await Runner().AdvanceAsync(snapshot.Id);
                Check(catalog.Remote.Submissions == submits, "Completed step re-ran.");

                foreach (var mode in new[] { "text-only", "unsupported-claim", "waiting_for_user", "waiting_external", "blocked" })
                {
                    catalog.Local.Mode = mode;
                    var task = await Runner().DelegateAsync(new("need a verified deliverable", "local", "do work", 4));
                    var waiting = (await Runner().AdvanceAsync(task.Id))!;
                    Check(waiting.Result!.State == (mode is "text-only" or "unsupported-claim" ? "blocked" : mode), "Answer completion was mistaken for task completion: " + mode);
                    var oldRequest = waiting.Steps[0].Request; var count = catalog.Local.Submissions;
                    waiting = (await Runner().AdvanceAsync(task.Id))!;
                    Check(catalog.Local.Submissions == count && waiting.Steps[0].Request == oldRequest, "Waiting step was dispatched again.");
                    var action = new WorkflowTaskAction(Guid.NewGuid(), waiting.Revision, "input", "delegate", Input: "Receipt and requested user detail supplied");
                    var supplied = (await Runner().ActAsync(task.Id, action))!;
                    Check(supplied.Result!.State == "completed" && supplied.Steps[0].Attempts.Count == 1 && supplied.CallsUsed == 2, "Follow-up did not retain the original attempt or complete with evidence.");
                    var again = (await Runner().ActAsync(task.Id, action))!;
                    Check(again.Revision == supplied.Revision && catalog.Local.Submissions == count + 1, "Duplicate follow-up repeated a call.");
                    await Reject<WorkflowTaskConflictException>(() => Runner().ActAsync(task.Id, action with { Input = "conflicting" }));
                }

                catalog.Local.Mode = "waiting_for_user";
                var budget = await Runner().DelegateAsync(new("budget", "local", "work", 1));
                var limited = (await Runner().AdvanceAsync(budget.Id))!; var before = catalog.Local.Submissions;
                await Reject<WorkflowTaskConflictException>(() => Runner().ActAsync(budget.Id, new(Guid.NewGuid(), limited.Revision, "input", "delegate", Input: "more")));
                Check(catalog.Local.Submissions == before, "Budget overflow dispatched.");

                catalog.Remote.Mode = "needs_reconciliation";
                var reconcile = await Runner().DelegateAsync(new("unknown effect", "remote", "work", 4));
                var unknown = (await Runner().AdvanceAsync(reconcile.Id))!; var effect = catalog.Remote.Effects;
                await Reject<WorkflowTaskConflictException>(() => Runner().ActAsync(reconcile.Id,
                    new(Guid.NewGuid(), unknown.Revision, "resume", "delegate", unknown.Steps[0].Invocation!.Revision)));
                var verified = (await Runner().ActAsync(reconcile.Id, new(Guid.NewGuid(), unknown.Revision, "reconcile", "delegate",
                    unknown.Steps[0].Invocation!.Revision, Outcome: "completed", Evidence: "Checked external receipt")))!;
                Check(verified.Steps[0].State == "paused", "Reconciliation did not propagate remote pause.");
                var resume = new WorkflowTaskAction(Guid.NewGuid(), verified.Revision, "resume", "delegate", verified.Steps[0].Invocation!.Revision);
                var resumed = (await Runner().ActAsync(reconcile.Id, resume))!;
                Check(resumed.Result!.State == "completed" && catalog.Remote.Effects == effect && resumed.Steps[0].Invocation!.RunId == unknown.Steps[0].Invocation!.RunId,
                    "Reconciliation/resume repeated an effect or changed the run.");

                catalog.Local.Mode = "running"; catalog.Local.LoseCancel = true;
                var cancellation = await Runner().CreateTaskAsync(new("cancel mixed plan", [Step("active"), Step("never", "remote") with { DependsOn = ["active"] }]));
                var running = (await Runner().AdvanceAsync(cancellation.Id))!;
                var cancel = new WorkflowTaskAction(Guid.NewGuid(), running.Revision, "cancel");
                var cancelling = (await Runner().ActAsync(cancellation.Id, cancel))!;
                Check(cancelling.Result!.State == "waiting_external" && cancelling.Steps[1].State == "cancelled", "Unknown cancellation reported completion.");
                var stopped = (await Runner().AdvanceAsync(cancellation.Id))!;
                Check(stopped.Result!.State == "cancelled" && stopped.Steps[0].Result!.State == "cancelled" && catalog.Local.Cancellations == 1 && stopped.Steps[1].Request is null, "Cancellation replayed or retained an unconfirmed step result.");

                catalog.Local.Mode = "lost";
                var frozen = await Runner().DelegateAsync(new("frozen identity", "local", "work"));
                var active = (await Runner().AdvanceAsync(frozen.Id))!;
                catalog.LocalIdentity = "changed";
                await Reject<WorkflowTaskConflictException>(() => Runner().AdvanceAsync(frozen.Id));
                catalog.LocalIdentity = "local-v1";
                Check((await Runner().AdvanceAsync(frozen.Id))!.Result!.State == "completed", "Restored identity could not query old intent.");

                // Crash window after durable intent, before dispatch: query only, even when no claim was ever sent.
                catalog.Local.Mode = "good";
                var fault = new FaultStore(Open());
                var intent = await Runner(fault).DelegateAsync(new("intent crash", "local", "work"));
                before = catalog.Local.Submissions; fault.AfterIssued = true;
                await Reject<IOException>(() => Runner(fault).AdvanceAsync(intent.Id));
                var recovered = (await Runner().AdvanceAsync(intent.Id))!;
                Check(catalog.Local.Submissions == before && recovered.Result!.State == "waiting_external", "Uncertain pre-dispatch intent was replayed.");
                Console.WriteLine($"Task workflows ({backend}): frozen plan/provider/router/participants, evidence vs claims, waits/follow-up, budget, intent crash, cancel and reconciliation propagation passed.");
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }
    private sealed class FaultStore(IWorkflowStore inner) : IWorkflowStore
    {
        public bool AfterIssued;
        public Task<WorkflowSnapshot?> GetAsync(Guid id, CancellationToken ct) => inner.GetAsync(id, ct);
        public async Task<WorkflowSnapshot> CommitAsync(WorkflowSnapshot value, long? revision, CancellationToken ct)
        {
            var result = await inner.CommitAsync(value, revision, ct);
            if (AfterIssued && value.Steps.Any(step => step.State == "issued")) { AfterIssued = false; throw new IOException("crash after intent commit"); }
            return result;
        }
    }
    private sealed class Planner : IWorkflowPlanProvider
    {
        public int Calls;
        public WorkflowComponent Component { get; } = new("spy", "1");
        public ValueTask<IReadOnlyList<WorkflowStep>> CreateAsync(WorkflowTaskRequest request, CancellationToken ct) { Calls++; return ValueTask.FromResult(request.Steps); }
    }
    private sealed class Router : IWorkflowRouter
    {
        public int Calls; public string Choice = "remote"; public string Version = "1";
        public WorkflowComponent Component => new("count", Version);
        public ValueTask<WorkflowRouteChoice> SelectAsync(WorkflowRouteContext context, CancellationToken ct) { Calls++; return ValueTask.FromResult(new WorkflowRouteChoice(Choice, "Test decision")); }
    }
    private sealed class ChangedPolicy : IWorkflowResultPolicy
    {
        public WorkflowComponent Component { get; } = new("task", "2");
        public ValueTask<InvocationTaskResult> EvaluateAsync(WorkflowResultContext context, CancellationToken ct) => throw new Exception("Changed policy must not execute.");
    }
    private sealed class Catalog : IWorkflowAgentCatalog
    {
        public Actor Local { get; } = new(); public Actor Remote { get; } = new(); public Actor Supervisor { get; } = new();
        public Actor[] All => [Local, Remote, Supervisor];
        public string LocalIdentity = "local-v1";
        public Task<WorkflowParticipant?> ResolveAsync(string id, CancellationToken ct)
        {
            var actor = id == "local" ? Local : id == "remote" ? Remote : id == "supervisor" ? Supervisor : null;
            return Task.FromResult(actor is null ? null : new WorkflowParticipant(new(id, id, id == "remote" ? "remote" : "local", "1",
                id == "local" ? LocalIdentity : id + "-v1", actor.Session, actor.Capabilities), actor));
        }
    }
    private sealed class Actor : IAgentInvocation
    {
        public Guid Session { get; } = Guid.NewGuid();
        public string Mode = "good"; public int Submissions, Effects, Cancellations; public bool LoseCancel;
        public InvocationCapabilities Capabilities { get; } = new(false, false) { Approval = true, Reconciliation = true, TaskResults = true };
        private readonly Dictionary<Guid, InvocationStatus> replies = [];
        public Task<InvocationStatus> SubmitAsync(InvocationRequest request, CancellationToken ct = default)
        {
            Submissions++; var followup = request.Prompt!.Contains("User/external follow-up:");
            var mode = followup ? "good" : Mode;
            var state = mode is "running" or "needs_reconciliation" ? mode : "completed";
            var run = Guid.NewGuid(); var fact = new InvocationEvidence("receipt", "artifact", run, "https://example.invalid/receipt/" + run, "Fixture checked delivery");
            InvocationTaskResult? result = mode is "text-only" or "route" ? null : mode == "unsupported-claim" ? new("completed", "Done", []) :
                mode is "waiting_for_user" or "waiting_external" or "blocked" ? new(mode, "Need more information", []) : new("completed", "Delivered", [fact]);
            var value = new InvocationStatus(request.InvocationId, run, state, 1) { Output = mode == "route" ? "remote" : "已完成", Evidence = [fact], TaskResult = result };
            replies.Add(request.InvocationId, value);
            if (mode is "good" or "lost" or "needs_reconciliation") Effects++;
            if (mode == "lost") throw new TimeoutException();
            return Task.FromResult(value);
        }
        public Task<InvocationStatus?> QueryAsync(Guid sessionId, Guid id, CancellationToken ct = default) => Task.FromResult(replies.GetValueOrDefault(id));
        public Task<InvocationStatus?> CancelAsync(Guid sessionId, Guid id, CancellationToken ct = default)
        { Cancellations++; replies[id] = replies[id] with { State = "cancelled" }; return Task.FromResult(LoseCancel ? null : replies.GetValueOrDefault(id)); }
        public Task<InvocationStatus> ReconcileAsync(InvocationRequest request, CancellationToken ct = default) => Continue(request, "paused");
        public Task<InvocationStatus> DecideAsync(InvocationRequest request, CancellationToken ct = default) => Continue(request, "paused");
        public Task<InvocationStatus> ResumeAsync(InvocationRequest request, CancellationToken ct = default) => Continue(request, "completed");
        private Task<InvocationStatus> Continue(InvocationRequest request, string state)
        {
            Submissions++; var original = replies.Values.Last(item => item.RunId == request.RunId);
            var value = original with { InvocationId = request.InvocationId, State = state, Revision = request.Revision + 1 };
            replies.Add(request.InvocationId, value); return Task.FromResult(value);
        }
    }
}

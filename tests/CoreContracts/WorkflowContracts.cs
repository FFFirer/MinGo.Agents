using MinGo.Agents.Invocation;
using MinGo.Agents.Orchestration;

internal static class WorkflowContracts
{
    public static async Task VerifyAsync(string directory)
    {
        var backend = new Backend();
        WorkflowRunner Open() => new(new FileWorkflowStore(Path.Combine(directory, "runs")),
            new InvocationClient(Path.Combine(directory, "invocations"), backend));
        var supervisor = Guid.NewGuid();
        var delegateSession = Guid.NewGuid();
        try
        {
            await Open().CreateAsync([
                new("a", supervisor, "first", ["b"]),
                new("b", delegateSession, "{output}", InputFrom: "a")
            ]);
            throw new Exception("Workflow accepted a cycle.");
        }
        catch (ArgumentException error) when (error.Message.Contains("cycle", StringComparison.Ordinal)) { }
        Check(backend.Requests.Count == 0 && !Directory.Exists(directory), "A rejected plan wrote state or dispatched.");
        Console.WriteLine("Workflow: dependency cycle rejected before persistence or dispatch");

        var run = await Open().CreateAsync([
            new("wrong", delegateSession, "unused", RouteFrom: "route", RouteEquals: "other"),
            new("delegate", delegateSession, "Handle {output}", InputFrom: "route", RouteFrom: "route", RouteEquals: "worker"),
            new("route", supervisor, "Choose worker")
        ]);
        var pending = (await Open().AdvanceAsync(run.Id))!;
        var original = pending.Steps[0].Request!;
        Check(pending.Steps[0].State == "pending_confirmation", "Expected a lost submission response.");
        var recovered = (await Open().AdvanceAsync(run.Id))!;
        Check(recovered.Steps[0].Request == original &&
              recovered.Steps.Select(step => step.State).SequenceEqual(["completed", "skipped", "paused"]),
            "Recovery did not reuse the committed invocation and select the matching route.");
        await Open().AdvanceAsync(run.Id, "delegate", revision: 2);
        Check(backend.Requests.Count == 2 && backend.Queries.Contains(original.InvocationId) &&
              backend.Requests[1].SessionId == delegateSession && backend.Requests[1].Prompt == "Handle worker",
            "Recovery repeated a side effect or lost the mapped prompt.");
        var paused = recovered.Steps[2].Invocation!;
        var resumed = (await Open().AdvanceAsync(run.Id, "delegate", paused.Revision))!;
        await Open().AdvanceAsync(run.Id, "delegate", paused.Revision);
        Check(resumed.Steps[2].Invocation is { State: "completed", Revision: 2 } status &&
              status.RunId == paused.RunId && backend.Requests.Count == 3 &&
              backend.Requests[2].RunId == paused.RunId && backend.Requests[2].InvocationId != paused.InvocationId,
            "Paused step did not resume the original run exactly once.");
        Console.WriteLine("Workflow: recovered committed invocation once, mapped output, routed delegation and resumed original run");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class Backend : IInvocationBackend
    {
        public InvocationCapabilities Capabilities { get; } = new(false, false);
        public List<InvocationRequest> Requests { get; } = [];
        public List<Guid> Queries { get; } = [];
        private readonly Dictionary<Guid, InvocationStatus> results = [];

        public Task<InvocationStatus?> DispatchAsync(InvocationRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            var paused = Requests.Count == 2;
            var status = new InvocationStatus(request.InvocationId, request.RunId ?? request.InvocationId,
                paused ? "paused" : "completed", request.Revision is { } revision ? revision + 1 : 1)
                { Output = paused ? null : "worker" };
            results.Add(request.InvocationId, status);
            return Requests.Count == 1 ? throw new TimeoutException() : Task.FromResult<InvocationStatus?>(status);
        }

        public Task<InvocationStatus?> QueryAsync(Guid sessionId, Guid invocationId, CancellationToken ct)
        {
            Queries.Add(invocationId);
            return Task.FromResult(results.GetValueOrDefault(invocationId));
        }

        public Task<InvocationStatus?> CancelAsync(Guid sessionId, Guid invocationId, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}

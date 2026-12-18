using MinGo.Agents.Core;
using MinGo.Agents.Harness;

internal static class CompositionIdentityContracts
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new Exception($"Expected {typeof(T).Name}."); }
    private static async Task Drain(IAsyncEnumerable<AgentEvent> events) { await foreach (var _ in events) { } }

    public static async Task VerifyAsync()
    {
        // Declarative identity depends on component ID, version and declared semantics only.
        var component = new HarnessComponent("approval-policy", "1");
        Check(HarnessCallbackIdentity.Describe(component) == HarnessCallbackIdentity.Describe(new HarnessComponent("approval-policy", "1")),
            "Declarative identity must be deterministic.");
        Check(HarnessCallbackIdentity.Describe(component) != HarnessCallbackIdentity.Describe(new HarnessComponent("approval-policy", "2")) &&
            HarnessCallbackIdentity.Describe(component) != HarnessCallbackIdentity.Describe(new HarnessComponent("other", "1")) &&
            HarnessCallbackIdentity.Describe(component) != HarnessCallbackIdentity.Describe(component with { Before = ["a"] }),
            "Declarative identity must reflect component ID, version and ordering semantics.");
        Func<ToolCall, bool> undeclared = _ => true;
        Func<ToolCall, bool> undeclaredOther = call => call.Name.Length > 0;
        Check(HarnessCallbackIdentity.Describe((Delegate?)null, component) == "" &&
            HarnessCallbackIdentity.Describe(undeclared, null) == HarnessCallbackIdentity.Describe(undeclaredOther, null) &&
            HarnessCallbackIdentity.Describe(undeclared, null) != "",
            "Undeclared callback identity must distinguish presence without depending on method names or IL.");

        var store = new InMemorySessionStore();
        AgentRuntime Runtime(Func<ToolCall, bool> approve, HarnessComponent identity) =>
            AgentRuntime.CreateDirect(store, [new("fake", new ApprovalProbe())], [new("fake", "fake", "fake")],
                tools: [AgentTool.UtcTime], harnesses: [new("general", "General", "", ["utc_time"], 2)],
                options: new() { RequiresApproval = approve, RequiresApprovalComponent = identity });

        static bool ApproveAll(ToolCall call) => true;
        static bool ApproveRenamed(ToolCall call) => true;

        async Task<(Guid SessionId, AgentRun Run)> Pause(Func<ToolCall, bool> approve)
        {
            var runtime = Runtime(approve, new HarnessComponent("host-approval", "1"));
            var session = await runtime.CreateAsync("fake", null, "general");
            await Drain(runtime.RunAsync(session.Id, "pause"));
            var saved = (await runtime.GetAsync(session.Id))!;
            var run = saved.Runs.Single();
            Check(run.Status == "waiting_for_human" && run.CompositionHash is not null, "Expected waiting approval run.");
            return (session.Id, run);
        }

        var first = await Pause(ApproveAll);
        await Drain(Runtime(ApproveRenamed, new HarnessComponent("host-approval", "1"))
            .DecideAsync(first.SessionId, first.Run.Id, new(first.Run.ApprovalId!.Value, first.Run.Revision, true)));
        Check((await store.GetAsync(first.SessionId, default))!.Runs.Single().Status == "completed",
            "A renamed callback with the same declared component must resume.");

        var second = await Pause(ApproveAll);
        await Reject<InvalidOperationException>(() => Drain(Runtime(ApproveAll, new HarnessComponent("host-approval", "2"))
            .DecideAsync(second.SessionId, second.Run.Id, new(second.Run.ApprovalId!.Value, second.Run.Revision, true))));
        await Drain(Runtime(ApproveAll, new HarnessComponent("host-approval", "1"))
            .DecideAsync(second.SessionId, second.Run.Id, new(second.Run.ApprovalId!.Value, second.Run.Revision, true)));
        Console.WriteLine("Composition identity: declarative ID/version/semantic hash, rename stability and versioned resume passed.");
    }

    private sealed class ApprovalProbe : IModelProvider
    {
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct) =>
            Task.FromResult(request.Messages.Any(message => message.Role == "tool")
                ? new AgentMessage("assistant", "done")
                : new AgentMessage("assistant", "") { Calls = [new("effect", "utc_time", "{}")] });
    }
}

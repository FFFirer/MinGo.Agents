using MinGo.Agents.Core;
using MinGo.Agents.Harness;

internal static class CompositionIdentityContracts
{
    private static void Check(bool value, string message) { Xunit.Assert.True(value, message); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } Xunit.Assert.Fail($"Expected {typeof(T).Name}."); }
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

        // Old-style builder RequireApproval(Func) without an explicit version must distinguish
        // policies by declaring type + method signature, reject a same-version policy change and
        // still resume the original policy. The pre-fix sequence-only hash must be rejected.
        var legacyStore = new InMemorySessionStore();
        var legacyEffects = 0;
        var legacyTool = AgentTool.UtcTime with
        {
            Execute = (_, _) => { legacyEffects++; return ValueTask.FromResult("effect"); }
        };
        AgentRuntime LegacyRuntime(Func<ToolCall, bool> policy) => new HarnessBuilder()
            .AddModels([new("fake", new ApprovalProbe())], [new("fake", "fake", "fake")])
            .AddTools([legacyTool])
            .AddPreset(new("general", "General", "", ["utc_time"], 2))
            .RequireApproval(policy)
            .Build(legacyStore);
        var legacySession = await LegacyRuntime(LegacyApproveAll).CreateAsync("fake", null, "general");
        await Drain(LegacyRuntime(LegacyApproveAll).RunAsync(legacySession.Id, "pause"));
        var legacyRun = (await legacyStore.GetAsync(legacySession.Id, default))!.Runs.Single();
        Check(legacyRun is { Status: "waiting_for_human", CompositionHash: not null } && legacyEffects == 0,
            "Expected waiting legacy builder approval run.");
        await Reject<InvalidOperationException>(() => Drain(LegacyRuntime(LegacyApproveChanged)
            .DecideAsync(legacySession.Id, legacyRun.Id, new(legacyRun.ApprovalId!.Value, legacyRun.Revision, true))));
        Check(legacyEffects == 0 && (await legacyStore.GetAsync(legacySession.Id, default))!.Runs.Single().Status == "waiting_for_human",
            "Same-version old-style approval policy change executed an approved operation.");
        await Drain(LegacyRuntime(LegacyApproveAll)
            .DecideAsync(legacySession.Id, legacyRun.Id, new(legacyRun.ApprovalId!.Value, legacyRun.Revision, true)));
        Check(legacyEffects == 1 && (await legacyStore.GetAsync(legacySession.Id, default))!.Runs.Single().Status == "completed",
            "Original old-style approval policy did not resume once.");

        var staleStore = new InMemorySessionStore();
        var staleEffects = 0;
        var staleTool = AgentTool.UtcTime with
        {
            Execute = (_, _) => { staleEffects++; return ValueTask.FromResult("effect"); }
        };
        AgentRuntime StaleRuntime(Func<ToolCall, bool> policy) => new HarnessBuilder()
            .AddModels([new("fake", new ApprovalProbe())], [new("fake", "fake", "fake")])
            .AddTools([staleTool])
            .AddPreset(new("general", "General", "", ["utc_time"], 2))
            .RequireApproval(policy)
            .Build(staleStore);
        var staleSession = await StaleRuntime(LegacyApproveAll).CreateAsync("fake", null, "general");
        await Drain(StaleRuntime(LegacyApproveAll).RunAsync(staleSession.Id, "pause"));
        var staleSaved = (await staleStore.GetAsync(staleSession.Id, default))!;
        var staleRun = staleSaved.Runs.Single();
        var preFixHash = PreFixSequenceHash(staleTool);
        Check(preFixHash != staleRun.CompositionHash, "Pre-fix sequence hash unexpectedly matched the new policy fingerprint.");
        await staleStore.CommitAsync(staleSaved with { Runs = [staleRun with { CompositionHash = preFixHash }] }, staleSaved.Revision, default);
        await Reject<InvalidOperationException>(() => Drain(StaleRuntime(LegacyApproveAll)
            .DecideAsync(staleSession.Id, staleRun.Id, new(staleRun.ApprovalId!.Value, staleRun.Revision, true))));
        Check(staleEffects == 0 && (await staleStore.GetAsync(staleSession.Id, default))!.Runs.Single().Status == "waiting_for_human",
            "Ambiguous pre-fix sequence approval fingerprint was accepted.");

        Console.WriteLine("Composition identity: declarative ID/version/semantic hash, rename stability, versioned resume and legacy policy migration passed.");
    }

    private static bool LegacyApproveAll(ToolCall call) => true;
    private static bool LegacyApproveChanged(ToolCall call) => false;

    // Exact pre-fix HEAD (f5630c1) fingerprint for one old-style builder approval using approval:0@1.
    private static string PreFixSequenceHash(AgentTool tool)
    {
        var approval = HarnessComposition.Freeze(new HarnessComponent("approval:0", "1"));
        var pipeline = HarnessComposition.Hash(new
        {
            Components = new[] { approval },
            Runs = Array.Empty<string>(),
            Models = Array.Empty<string>(),
            Tools = Array.Empty<string>(),
            Authorizers = Array.Empty<string>(),
            Projectors = Array.Empty<string>(),
            Filters = Array.Empty<string>(),
            Observers = Array.Empty<string>(),
            Compatibility = new[] { HarnessCallbackIdentity.Describe(approval) },
            HostApproval = "",
            HostGeneralTools = ""
        });
        var plan = HarnessPlan.Compile(new HarnessDefinition("general", "General", "", ["utc_time"], 2));
        return HarnessComposition.Hash(new
        {
            Pipeline = pipeline,
            CompositionVersion = "1",
            ToolPolicyVersion = 2,
            Approval = "harness-builder-policy-v1",
            Workspace = "",
            General = "",
            Provider = new { Id = "fake", Revision = "1" },
            Plan = plan,
            Tools = new[] { new { Key = "utc_time", tool.Revision, tool.Definition } }
        });
    }

    private sealed class ApprovalProbe : IModelProvider
    {
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct) =>
            Task.FromResult(request.Messages.Any(message => message.Role == "tool")
                ? new AgentMessage("assistant", "done")
                : new AgentMessage("assistant", "") { Calls = [new("effect", "utc_time", "{}")] });
    }
}

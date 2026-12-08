using System.Runtime.CompilerServices;
using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;
using MinGo.Agents.Hosting;
using MinGo.Agents.Invocation;
using MinGo.Agents.Orchestration;
using MinGo.Agents.Providers;

internal static class RefactoringContracts
{
    public static async Task VerifyAsync()
    {
        VerifyDependencies();
        await VerifyLoopSnapshotsAsync();
        await VerifyProducerCleanupAsync();
        await VerifyCompositionAsync();
        await VerifyRouteSnapshotAsync();
        var directory = Path.Combine(Path.GetTempPath(), "mingo-refactor-" + Guid.NewGuid());
        try
        {
            await VerifyWorkflowStoreAsync(new InMemoryWorkflowStore());
            await VerifyWorkflowStoreAsync(new FileWorkflowStore(directory));
            await VerifyLegacyWorkflowAsync(directory);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        Console.WriteLine("Refactoring: dependency isolation, stable snapshots, producer cleanup, streaming middleware, dynamic tools, frozen routes and workflow stores");
    }

    private static void VerifyDependencies()
    {
        Check(typeof(IAgentInvocation).Assembly.GetReferencedAssemblies().All(reference =>
            !reference.Name!.StartsWith("MinGo.Agents.", StringComparison.Ordinal)), "Invocation depends on an implementation layer.");
        Check(typeof(WorkflowRunner).Assembly.GetReferencedAssemblies().Where(reference =>
            reference.Name!.StartsWith("MinGo.Agents.", StringComparison.Ordinal)).All(reference =>
            reference.Name == "MinGo.Agents.Invocation"), "Orchestration depends on Hosting or Harness.");
        Check(typeof(AgentRuntime).Assembly.GetReferencedAssemblies().All(reference =>
            !reference.Name!.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)), "Harness requires SQLite.");
        Check(typeof(AgentEvent).Assembly == typeof(ISessionStore).Assembly &&
            typeof(ModelUpdate).Assembly == typeof(ProtocolModelProvider).Assembly, "Contracts belong to the wrong layer.");
    }

    private static async Task VerifyLoopSnapshotsAsync()
    {
        var calls = new List<ToolCall> { new("tool", "count", "{}") };
        var effects = 0;
        var provider = new DelegateProvider((_, _) => Task.FromResult(effects == 0
            ? new AgentMessage("assistant", "") { Calls = calls }
            : new AgentMessage("assistant", "done")));
        var tool = new AgentTool(new("count", "Count once", Schema()), (_, _) =>
        {
            effects++;
            return ValueTask.FromResult("counted");
        });
        var loop = new AgentLoop(provider, new("model", "provider", "model"));
        var checkpoints = new List<AgentLoopSnapshot>();
        AgentLoopSnapshot? observed = null;
        await foreach (var update in loop.RunAsync(new(Guid.NewGuid(), [], new Dictionary<string, AgentTool> { ["count"] = tool }),
            actions: new() { Checkpoint = (snapshot, _) => { checkpoints.Add(snapshot); return Task.CompletedTask; } }))
        {
            if (update.Type == "tool_start") observed = loop.Snapshot;
        }
        calls.Clear();
        Check(effects == 1 && observed?.Tools.Single().Status == "running" &&
            observed.Progress?.Pending.Single().Status == "running", "A returned snapshot changed after execution.");
        Check(checkpoints.Any(snapshot => snapshot.Progress?.Pending.SingleOrDefault()?.Status == "running") &&
            loop.Snapshot.Tools.Single().Status == "completed" && loop.Snapshot.Result?.Output == "done",
            "Checkpoints did not capture execution state.");
        Check(observed!.Progress!.Context.Last().Calls!.Count == 1, "Snapshot retained the provider's mutable call list.");
        Check(loop.Snapshot.ToolMessages.First().Calls!.Count == 1, "Final tool history retained a mutable call list.");
    }

    private static async Task VerifyProducerCleanupAsync()
    {
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new DelegateProvider(async (onDelta, ct) =>
        {
            try
            {
                while (true) await onDelta!("delta");
            }
            finally { released.TrySetResult(); }
        });
        var loop = new AgentLoop(provider, new("model", "provider", "model"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using (var reader = loop.RunAsync(new(Guid.NewGuid(), [], new Dictionary<string, AgentTool>()),
            ct: timeout.Token).GetAsyncEnumerator())
        {
            Check(await reader.MoveNextAsync(), "The producer did not stream.");
        }
        await released.Task.WaitAsync(timeout.Token);
        Check(loop.Snapshot.Result?.Reason == AgentLoopEndReason.Interrupted, "Early stream disposal lost its end reason.");
    }

    private static async Task VerifyCompositionAsync()
    {
        var seen = new List<string>();
        var provider = new DelegateProvider(async (onDelta, _) =>
        {
            await onDelta!("live");
            return new("assistant", "live");
        });
        var runtime = new HarnessBuilder().AddModels([new("provider", provider)], [new("model", "provider", "model")])
            .AddGeneralTools(() => [AgentTool.UtcTime])
            .AddPreset(new("custom", "Custom", "", [], 2) { IncludeGeneralTools = true })
            .UseModel((request, onDelta, next, ct) =>
            {
                Check(request.Tools.Single().Name == "utc_time", "A custom plan cannot opt into dynamic tools.");
                return next(request, async delta =>
                {
                    seen.Add(delta);
                    if (onDelta is not null) await onDelta(delta);
                }, ct);
            }).Build(new InMemorySessionStore());
        var session = await runtime.CreateAsync("model", null, "custom");
        var events = await CollectAsync(runtime.RunAsync(session.Id, "hello"));
        Check(seen.SequenceEqual(["live"]) && events.Count(item => item.Type == "delta") == 1 &&
            (await runtime.GetAsync(session.Id))!.Runs.Single().Output == "live", "Streaming middleware lost or duplicated output.");
        await ThrowsAsync<ArgumentException>(() => Task.FromResult(new AgentModelCatalog([], [new("unknown", "absent", "unknown")])));
        await ThrowsAsync<ArgumentException>(() => Task.FromResult(new AgentModelCatalog([new("provider", provider)],
            [new("bad", "provider", "model") { DefaultReasoningEffort = "unsupported" }])));
        Check(HarnessPlan.Compile(new("legacy", "Legacy", "", ["same", "same"], 1)).ToolNames.Count == 2,
            "A previously valid saved plan became unreadable.");
    }

    private static async Task VerifyRouteSnapshotAsync()
    {
        var efforts = new[] { "low" };
        var modalities = new[] { "text" };
        var routes = new[] { new ModelProtocol("local") };
        routes[0] = routes[0] with { InputModalities = modalities, ReasoningEfforts = efforts };
        var models = new Dictionary<string, ModelRoute> { ["model"] = new("local", routes) };
        using var http = new HttpClient();
        var provider = new ProtocolModelProvider("connection", http, models, () => null,
            (_, _) => new Uri("https://contracts.invalid/inference"), false, true, null, "max_tokens")
        { Protocols = new Dictionary<string, IModelProtocol> { ["local"] = new LocalProtocol() } };
        var (binding, bound) = provider.BindRoute("model", null, true);
        efforts[0] = "high";
        modalities[0] = "image";
        routes[0] = new("removed");
        models.Clear();
        Check(provider.BindRoute("model", binding, true).Binding == binding, "External mutation changed a frozen route.");
        var response = await bound.CompleteAsync(new(Guid.NewGuid(), null, [], []) { ReasoningEffort = "low" }, null, default);
        Check(response.Text == "ok", "External mutation changed bound protocol capabilities.");
    }

    private static async Task VerifyWorkflowStoreAsync(IWorkflowStore store)
    {
        var invocation = new ImmediateInvocation();
        var runner = new WorkflowRunner(store, invocation);
        var dependencies = new[] { "first" };
        var snapshot = await runner.CreateAsync([
            new("second", Guid.NewGuid(), "Use {output}", dependencies, InputFrom: "first"),
            new("first", Guid.NewGuid(), "start")
        ]);
        dependencies[0] = "changed";
        Check(snapshot.Plan[1].DependsOn!.Single() == "first", "Workflow plan retained caller-owned dependencies.");
        var completed = (await new WorkflowRunner(store, invocation).AdvanceAsync(snapshot.Id))!;
        Check(completed.Steps.All(step => step.State == "completed") && invocation.Requests.Last().Prompt == "Use result",
            "Workflow store did not preserve dependencies and mapped output.");
        await ThrowsAsync<WorkflowRevisionConflictException>(() => store.CommitAsync(snapshot, snapshot.Revision, default));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => store.CommitAsync(completed, completed.Revision, cancelled.Token));
        Check((await store.GetAsync(snapshot.Id, default))!.Revision == completed.Revision, "Cancelled workflow commit changed storage.");
        if (snapshot.Plan is WorkflowStep[] plan) plan[0] = plan[0] with { Prompt = "mutated" };
        Check((await store.GetAsync(snapshot.Id, default))!.Plan[0].Prompt == "start", "Caller mutation changed workflow storage.");
    }

    private static async Task VerifyLegacyWorkflowAsync(string directory)
    {
        var legacy = new WorkflowSnapshot(Guid.NewGuid(), [new("legacy", Guid.NewGuid(), "hello")], [new("legacy", null, "waiting")]);
        var json = JsonSerializer.SerializeToNode(legacy)!.AsObject();
        json.Remove("Revision");
        await File.WriteAllTextAsync(Path.Combine(directory, $"{legacy.Id:N}.json"), json.ToJsonString());
        var store = new FileWorkflowStore(directory);
        var saved = (await store.GetAsync(legacy.Id, default))!;
        Check(saved.Revision == 0, "Legacy workflow revision was not zero.");
        var first = await store.CommitAsync(saved, 0, default);
        await ThrowsAsync<WorkflowRevisionConflictException>(() => new FileWorkflowStore(directory).CommitAsync(saved, 0, default));
        Check(first.Revision == 1, "Legacy workflow could not be upgraded.");
    }

    private static JsonElement Schema() => JsonSerializer.SerializeToElement(new { type = "object", properties = new { } });
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static async Task<List<AgentEvent>> CollectAsync(IAsyncEnumerable<AgentEvent> source)
    {
        var values = new List<AgentEvent>();
        await foreach (var value in source) values.Add(value);
        return values;
    }
    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private sealed class DelegateProvider(Func<Func<string, ValueTask>?, CancellationToken, Task<AgentMessage>> complete) : IModelProvider
    {
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta, CancellationToken cancellationToken) =>
            complete(onDelta, cancellationToken);
    }
    private sealed class LocalProtocol : IModelProtocol
    {
        public string Id => "local";
        public async IAsyncEnumerable<ModelUpdate> GenerateAsync(ProtocolCall call, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            ct.ThrowIfCancellationRequested();
            yield return new("ok");
        }
    }
    private sealed class ImmediateInvocation : IAgentInvocation
    {
        private readonly Dictionary<Guid, InvocationStatus> statuses = [];
        public List<InvocationRequest> Requests { get; } = [];
        public InvocationCapabilities Capabilities { get; } = new(true, true);
        public Task<InvocationStatus> SubmitAsync(InvocationRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(statuses[request.InvocationId] = new(request.InvocationId, Guid.NewGuid(), "completed") { Output = "result" });
        }
        public Task<InvocationStatus?> QueryAsync(Guid sessionId, Guid invocationId, CancellationToken ct = default) => Task.FromResult(statuses.GetValueOrDefault(invocationId));
        public Task<InvocationStatus?> CancelAsync(Guid sessionId, Guid invocationId, CancellationToken ct = default) => QueryAsync(sessionId, invocationId, ct);
        public Task<InvocationStatus> ResumeAsync(InvocationRequest request, CancellationToken ct = default) => SubmitAsync(request, ct);
    }
}

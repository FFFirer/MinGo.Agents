using System.Runtime.CompilerServices;
using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;

internal static class CompositionContracts
{
    private static HarnessDefinition Plan => new("general", "General", "", ["utc_time"], 3);
    private static HarnessBuilder Builder(IModelProvider? provider = null, HarnessDefinition? plan = null) => new HarnessBuilder()
        .AddModels([new("fake", provider ?? new Probe())], [new("fake", "fake", "fake")]).AddPreset(plan ?? Plan);
    private static async Task Drain(IAsyncEnumerable<AgentEvent> events)
    { await foreach (var item in events) { } }
    private static async Task Run(AgentRuntime runtime)
    {
        var session = await runtime.CreateAsync("fake", null, "general");
        await Drain(runtime.RunAsync(session.Id, "run"));
    }
    private static void Check(bool value, string message)
    { if (!value) throw new Exception(message); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    public static async Task VerifyAsync()
    {
        await Ordering();
        await TaskGuards();
        await StreamGuards();
        await Ownership();
        await Recovery();
        Console.WriteLine("Composition: stable ordering, invalid graph rejection, single-use/lifetime guards, detached work drain, scoped ownership and durable identity passed.");
    }

    private static async Task Ordering()
    {
        var log = new List<string>();
        var builder = Builder(new Probe(tools: true)).AddTools([AgentTool.UtcTime]);
        ModelMiddleware Model(string id) => async (request, delta, next, ct) =>
        { log.Add(id); return await next(request, delta, ct); };
        var before = new[] { "first" };
        builder.UseModel(new("last", After: ["first"]), Model("last"))
            .UseModel(new("first"), Model("first"))
            .UseModel(new("earliest", Before: before), Model("earliest"));
        before[0] = "missing";
        builder.UseTool(new("tool-inner", After: ["tool-outer"]), async (_, args, next, ct) =>
        { log.Add("tool-inner"); return await next(args, ct); });
        builder.UseTool(new("tool-outer"), async (_, args, next, ct) =>
        { log.Add("tool-outer"); return await next(args, ct); });
        builder.UseRun(new("run-inner", After: ["run-outer"]), (_, next, ct) => Observe("run-inner", next, ct));
        builder.UseRun(new("run-outer"), (_, next, ct) => Observe("run-outer", next, ct));
        var runtime = builder.Build(new InMemorySessionStore());
        builder.UseModel(new("later-mutation"), Model("must-not-run"));
        await Run(runtime);
        Check(log.SequenceEqual(["run-outer", "run-inner", "earliest", "first", "last", "tool-outer", "tool-inner",
            "earliest", "first", "last"]), "Composition order or frozen builder changed.");

        var factories = 0;
        HarnessMiddlewareInstance<ModelMiddleware> Factory()
        { factories++; return new(Model("invalid")); }
        foreach (var invalid in new[]
        {
            Builder().UseModelFactory(new("a", After: ["missing"]), Factory),
            Builder().UseModelFactory(new("a", After: ["b"]), Factory).UseModelFactory(new("b", After: ["a"]), Factory),
            Builder().UseModelFactory(new("a", Before: ["a"]), Factory),
            Builder().UseModelFactory(new("a", After: ["tool"]), Factory)
                .UseTool(new("tool"), (_, args, next, ct) => next(args, ct))
        })
            await Reject<ArgumentException>(() => Task.FromResult(invalid.Build(new InMemorySessionStore())));
        await Reject<ArgumentException>(() => Task.FromResult(Builder().UseModel(new("same"), Model("a"))
            .UseTool(new("same"), (_, args, next, ct) => next(args, ct))));
        Check(factories == 0, "Invalid graphs created execution resources.");

        async IAsyncEnumerable<AgentEvent> Observe(string id, Func<CancellationToken, IAsyncEnumerable<AgentEvent>> next,
            [EnumeratorCancellation] CancellationToken ct)
        {
            log.Add(id);
            await foreach (var item in next(ct)) yield return item;
            ct.ThrowIfCancellationRequested(); // Disposing next must not cancel its parent middleware.
        }
    }

    private static async Task TaskGuards()
    {
        ModelNext? retainedModel = null;
        ModelRequest? lastRequest = null;
        Func<JsonElement, CancellationToken, ValueTask<string>>? retainedTool = null;
        var executions = 0;
        var tool = AgentTool.UtcTime with { Execute = (_, _) => { executions++; return ValueTask.FromResult("effect"); } };
        var probe = new Probe(tools: true);
        var runtime = Builder(probe).AddTools([tool])
            .UseModel(async (request, delta, next, ct) =>
            {
                retainedModel = next; lastRequest = request;
                var result = await next(request, delta, ct);
                await Reject<InvalidOperationException>(() => next(request, delta, ct));
                return result;
            })
            .UseTool(async (_, args, next, ct) =>
            {
                retainedTool = next;
                var result = await next(args, ct);
                await Reject<InvalidOperationException>(() => next(args, ct).AsTask());
                return result;
            }).Build(new InMemorySessionStore());
        await Run(runtime);
        await Reject<InvalidOperationException>(() => retainedModel!(lastRequest!, null, default));
        await Reject<InvalidOperationException>(() => retainedTool!(JsonSerializer.SerializeToElement(new { }), default).AsTask());
        Check(probe.Calls == 2 && executions == 1, "Repeated next performed extra work.");

        // Concurrent callers race for the same next; exactly one gets the underlying operation.
        var raceProbe = new Probe();
        runtime = Builder(raceProbe).UseModel(async (request, delta, next, ct) =>
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                try { return await next(request, delta, ct); }
                catch (InvalidOperationException) { return null; }
            })));
            Check(results.Count(result => result is not null) == 1, "Concurrent next was not exclusive.");
            return results.Single(result => result is not null)!;
        }).Build(new InMemorySessionStore());
        await Run(runtime);
        Check(raceProbe.Calls == 1, "Concurrent model work duplicated.");

        foreach (var fail in new[] { false, true })
        {
            var blocking = new BlockingProbe();
            runtime = Builder(blocking).UseModel(async (request, delta, next, ct) =>
            {
                _ = next(request, delta, CancellationToken.None);
                await blocking.Started.Task;
                if (fail) throw new InvalidOperationException("middleware failed after dispatch");
                return new("assistant", "short circuit");
            }).Build(new InMemorySessionStore());
            await Reject<OperationCanceledException>(() => Run(runtime).WaitAsync(TimeSpan.FromSeconds(10)));
            Check(blocking.Exited, "Detached model work survived the invocation.");
        }

        var toolStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var toolExited = false;
        var detachedTool = AgentTool.UtcTime with { Execute = async (_, ct) =>
        {
            toolStarted.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); return "unreachable"; }
            finally { toolExited = true; }
        } };
        runtime = Builder(new Probe(tools: true)).AddTools([detachedTool]).UseTool(async (definition, args, next, ct) =>
        {
            _ = next(args, CancellationToken.None);
            await toolStarted.Task;
            return "detached";
        }).Build(new InMemorySessionStore());
        await Reject<HarnessPolicyException>(() => Run(runtime).WaitAsync(TimeSpan.FromSeconds(10)));
        Check(toolExited, "Detached tool survived the invocation.");

        var untouched = new Probe();
        runtime = Builder(untouched).UseModel((request, delta, next, ct) =>
            { retainedModel = next; lastRequest = request; return Task.FromResult(new AgentMessage("assistant", "legal short circuit")); })
            .Build(new InMemorySessionStore());
        await Run(runtime);
        await Reject<InvalidOperationException>(() => retainedModel!(lastRequest!, null, default));
        Check(untouched.Calls == 0, "Model short circuit invoked the provider.");

        runtime = Builder(new Probe(tools: true)).AddTools([tool]).UseTool((_, args, next, ct) =>
        { retainedTool = next; return ValueTask.FromResult("legal short circuit"); }).Build(new InMemorySessionStore());
        await Run(runtime);
        await Reject<InvalidOperationException>(() => retainedTool!(JsonSerializer.SerializeToElement(new { }), default).AsTask());
        Check(executions == 1, "Tool short circuit or unused retained next executed work.");

        var racedEffects = 0;
        var racedTool = tool with { Execute = (_, _) => { Interlocked.Increment(ref racedEffects); return ValueTask.FromResult("one"); } };
        runtime = Builder(new Probe(tools: true)).AddTools([racedTool]).UseTool(async (_, args, next, ct) =>
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                try { return await next(args, ct); }
                catch (InvalidOperationException) { return null; }
            })));
            Check(results.Count(result => result is not null) == 1, "Concurrent tool next was not exclusive.");
            return results.Single(result => result is not null)!;
        }).Build(new InMemorySessionStore());
        await Run(runtime);
        Check(racedEffects == 1, "Concurrent tool next repeated a side effect.");

        var canceledProvider = new BlockingProbe();
        using var stop = new CancellationTokenSource();
        runtime = Builder(canceledProvider).UseModel((request, delta, next, _) => next(request, delta, CancellationToken.None))
            .Build(new InMemorySessionStore());
        var canceledSession = await runtime.CreateAsync("fake", null, "general");
        var running = Drain(runtime.RunAsync(canceledSession.Id, "cancel active", stop.Token));
        await canceledProvider.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await stop.CancelAsync();
        await Reject<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(10)));
        Check(canceledProvider.Exited && !runtime.IsRunning(canceledSession.Id), "Middleware bypassed parent cancellation.");
    }

    private static async Task StreamGuards()
    {
        Func<CancellationToken, IAsyncEnumerable<AgentEvent>>? retained = null;
        IAsyncEnumerable<AgentEvent>? delayed = null;
        var store = new InMemorySessionStore();
        var provider = new Probe();
        var runtime = Builder(provider).UseRun((_, next, ct) => Guard(next, ct)).Build(store);
        await Run(runtime);
        await Reject<InvalidOperationException>(() => Drain(retained!(default)));
        await Reject<InvalidOperationException>(() => Drain(delayed!));
        Check(provider.Calls == 1, "A retained Run next dispatched work.");

        async IAsyncEnumerable<AgentEvent> Guard(Func<CancellationToken, IAsyncEnumerable<AgentEvent>> next,
            [EnumeratorCancellation] CancellationToken ct)
        {
            retained = next;
            var once = next(ct);
            await Reject<InvalidOperationException>(() => Drain(next(ct)));
            await foreach (var item in once) yield return item;
            await Reject<InvalidOperationException>(() => Drain(once));
            delayed = once;
        }

        // Calling next without enumerating must not allow enumeration after the middleware ends.
        runtime = Builder(provider).UseRun((_, next, ct) => Defer(next, ct)).Build(store);
        await Run(runtime);
        await Reject<InvalidOperationException>(() => Drain(delayed!));
        Check(provider.Calls == 1, "Deferred next escaped its invocation.");
        async IAsyncEnumerable<AgentEvent> Defer(Func<CancellationToken, IAsyncEnumerable<AgentEvent>> next,
            [EnumeratorCancellation] CancellationToken ct)
        { delayed = next(ct); yield return new("done"); await Task.CompletedTask; }

        runtime = Builder(provider).UseRun((_, next, ct) => Capture(next, ct)).Build(store);
        await Run(runtime);
        await Reject<InvalidOperationException>(() => Drain(retained!(default)));
        async IAsyncEnumerable<AgentEvent> Capture(Func<CancellationToken, IAsyncEnumerable<AgentEvent>> next,
            [EnumeratorCancellation] CancellationToken ct)
        { retained = next; yield return new("done"); await Task.CompletedTask; }

        runtime = Builder(provider).UseRun((_, next, ct) => Race(next, ct)).Build(store);
        await Run(runtime);
        Check(provider.Calls == 2, "Concurrent Run next dispatched extra work.");
        async IAsyncEnumerable<AgentEvent> Race(Func<CancellationToken, IAsyncEnumerable<AgentEvent>> next,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                try { return next(ct); }
                catch (InvalidOperationException) { return null; }
            })));
            Check(results.Count(result => result is not null) == 1, "Concurrent Run next was not exclusive.");
            await foreach (var item in results.Single(result => result is not null)!) yield return item;
        }

        // A detached MoveNext must be canceled and drained before resources can be released.
        foreach (var concurrent in new[] { false, true })
        {
            var blocking = new BlockingProbe();
            runtime = Builder(blocking).UseRun((_, next, ct) => Detach(next, blocking, concurrent, ct)).Build(store);
            await Reject<OperationCanceledException>(() => Run(runtime).WaitAsync(TimeSpan.FromSeconds(10)));
            Check(blocking.Exited, "Detached Run enumeration survived its middleware.");
        }
        async IAsyncEnumerable<AgentEvent> Detach(Func<CancellationToken, IAsyncEnumerable<AgentEvent>> next,
            BlockingProbe blocking, bool concurrent, [EnumeratorCancellation] CancellationToken ct)
        {
            var iterator = next(CancellationToken.None).GetAsyncEnumerator();
            Check(await iterator.MoveNextAsync(), "Run did not publish its start.");
            _ = iterator.MoveNextAsync().AsTask();
            await blocking.Started.Task;
            if (concurrent) await Reject<InvalidOperationException>(() => iterator.MoveNextAsync().AsTask());
            yield return new("done");
        }
    }

    private static async Task Ownership()
    {
        var owned = new List<Resource>();
        var borrowed = new Resource();
        var builder = Builder().UseModel(new("borrowed"), borrowed.Model)
            .UseModelFactory(new("owned"), () =>
            {
                var resource = new Resource(); owned.Add(resource);
                return new(resource.Model, resource);
            });
        var runtime = builder.Build(new InMemorySessionStore());
        await Run(runtime);
        Check(owned.Single().Disposed == 1 && borrowed.Disposed == 0, "Middleware ownership changed.");
        var session = await runtime.CreateAsync("fake", null, "general");
        await using (var events = runtime.RunAsync(session.Id, "early close").GetAsyncEnumerator())
            Check(await events.MoveNextAsync(), "Run did not start.");
        Check(!runtime.IsRunning(session.Id) && owned.Count == 2 && owned.All(resource => resource.Disposed == 1),
            "Early close leaked execution resources.");
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        await Reject<OperationCanceledException>(() => Drain(runtime.RunAsync(session.Id, "cancel", stopped.Token)));
        Check(owned.Count == 2, "Already-canceled execution created resources.");

        var shared = new Resource();
        var cleanup = Builder().UseModelFactory(new("one"), () => new(shared.Model, shared))
            .UseModelFactory(new("two"), () => new(shared.Model, shared))
            .UseToolFactory(new("failure"), () => throw new InvalidOperationException("factory failed"));
        await Reject<InvalidOperationException>(() => Run(cleanup.Build(new InMemorySessionStore())));
        Check(shared.Disposed == 1, "Factory failure leaked or double-disposed resources.");

        var blocking = new BlockingProbe();
        var scoped = new Resource(() => Check(blocking.Exited, "Resource disposed before pending model exited."));
        runtime = Builder(blocking).UseModelFactory(new("detach"), () => new(async (request, delta, next, ct) =>
        {
            _ = next(request, delta, ct);
            await blocking.Started.Task;
            return new("assistant", "detached");
        }, scoped)).Build(new InMemorySessionStore());
        await Reject<OperationCanceledException>(() => Run(runtime).WaitAsync(TimeSpan.FromSeconds(10)));
        Check(scoped.Disposed == 1, "Detached failure leaked its owned resource.");

        var runResource = new Resource();
        var toolResource = new Resource();
        runtime = Builder(new Probe(tools: true)).AddTools([AgentTool.UtcTime])
            .UseRunFactory(new("run-resource"), () => new((_, next, ct) => next(ct), runResource))
            .UseToolFactory(new("tool-resource"), () => new((_, args, next, ct) => next(args, ct), toolResource))
            .Build(new InMemorySessionStore());
        await Run(runtime);
        Check(runResource.Disposed == 1 && toolResource.Disposed == 1, "Run/tool factories did not release resources.");

        var otherResource = new Resource();
        var throwingResource = new Resource(() => throw new InvalidOperationException("cleanup failure"));
        runtime = Builder().UseModelFactory(new("clean"), () => new(otherResource.Model, otherResource))
            .UseModelFactory(new("throwing"), () => new(throwingResource.Model, throwingResource))
            .Build(new InMemorySessionStore());
        await Reject<AggregateException>(() => Run(runtime));
        Check(throwingResource.Disposed == 1 && otherResource.Disposed == 1, "Cleanup failure prevented other resources from releasing.");

        var faultResource = new Resource();
        runtime = Builder().UseRunFactory(new("run-fault"), () => new((_, _, _) => throw new InvalidOperationException("run fault"), faultResource))
            .Build(new InMemorySessionStore());
        await Reject<InvalidOperationException>(() => Run(runtime));
        Check(faultResource.Disposed == 1, "Synchronous Run middleware failure leaked resources.");
    }

    private static async Task Recovery()
    {
        var directory = Directory.CreateTempSubdirectory("mingo-composition-").FullName;
        try
        {
            var memory = new InMemorySessionStore();
            foreach (var open in new Func<ISessionStore>[] { () => memory,
                () => new FileSessionStore(Path.Combine(directory, "json")),
                () => new SqliteSessionStore(Path.Combine(directory, "sqlite.db")) })
            {
                var effects = 0;
                var tool = AgentTool.UtcTime with { Execute = (_, _) => { effects++; return ValueTask.FromResult("effect"); } };
                HarnessBuilder Configure(string version, int planVersion = 1) => Builder(new Probe(tools: true), Plan with { Version = planVersion }).AddTools([tool])
                    .UseTool(new("audit", version), (_, args, next, ct) => next(args, ct)).RequireApproval(_ => true);
                var runtime = Configure("1").Build(open());
                var session = await runtime.CreateAsync("fake", null, "general");
                await Drain(runtime.RunAsync(session.Id, "approval"));
                var saved = (await runtime.GetAsync(session.Id))!;
                var waiting = saved.Runs.Single();
                var decision = new ApprovalDecision(waiting.ApprovalId!.Value, waiting.Revision, true);
                Check(waiting.CompositionHash is { Length: > 0 } && effects == 0, "Missing durable identity or approval side effect.");
                await Reject<InvalidOperationException>(() => Drain(Configure("2").Build(open()).DecideAsync(session.Id, waiting.Id, decision)));
                await Reject<InvalidOperationException>(() => Drain(Configure("1").Build(open(), new() { CompositionVersion = "2" })
                    .DecideAsync(session.Id, waiting.Id, decision)));
                Check(effects == 0, "Changed composition replayed an approval.");
                runtime.SetTools([tool with { Revision = "2" }]);
                await Reject<InvalidOperationException>(() => Drain(runtime.DecideAsync(session.Id, waiting.Id, decision)));
                runtime.SetTools([tool]);
                runtime.SetModelCatalog(new([new ModelProviderRegistration("fake", new Probe()) { Revision = "2" }], [new("fake", "fake", "fake")]));
                await Reject<InvalidOperationException>(() => Drain(runtime.DecideAsync(session.Id, waiting.Id, decision)));
                Check(effects == 0, "Changed tool/provider revision executed an approved operation.");

                var store = open();
                saved = await store.CommitAsync(saved with { Runs = [waiting with { CompositionHash = null }] }, saved.Revision, default);
                await Reject<InvalidOperationException>(() => Drain(Configure("1").Build(open()).DecideAsync(session.Id, waiting.Id, decision)));
                Check((await Configure("1").Build(open()).GetAsync(session.Id))!.Runs.Single().Status == "waiting_for_human",
                    "Legacy history was lost.");
                await store.CommitAsync(saved with { Runs = [waiting] }, saved.Revision, default);
                runtime = Configure("1", planVersion: 2).Build(open());
                await Drain(runtime.DecideAsync(session.Id, waiting.Id, decision));
                await Drain(runtime.DecideAsync(session.Id, waiting.Id, decision));
                var completed = (await runtime.GetAsync(session.Id))!;
                Check(effects == 1 && completed.Runs.Single().Status == "completed" && completed.Plan.Version == 1,
                    "Matching composition did not resume exactly once.");
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    private sealed class Probe(bool tools = false) : IModelProvider
    {
        public int Calls;
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(tools && !request.Messages.Any(message => message.Role == "tool")
                ? new AgentMessage("assistant", "") { Calls = [new("effect", "utc_time", "{}")] }
                : new AgentMessage("assistant", "done"));
        }
    }
    private sealed class BlockingProbe : IModelProvider
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Exited;
        public async Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct)
        {
            Started.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); return new("assistant", "unreachable"); }
            finally { Exited = true; }
        }
    }
    private sealed class Resource(Action? onDispose = null) : IAsyncDisposable
    {
        public int Disposed;
        public Task<AgentMessage> Model(ModelRequest request, Func<string, ValueTask>? delta, ModelNext next, CancellationToken ct)
            => next(request, delta, ct);
        public ValueTask DisposeAsync()
        { Interlocked.Increment(ref Disposed); onDispose?.Invoke(); return ValueTask.CompletedTask; }
    }
}

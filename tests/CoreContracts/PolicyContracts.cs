using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;

internal static class PolicyContracts
{
    private const string Secret = "PRIVATE-TOKEN";
    private static HarnessDefinition Plan => new("policy", "Policy", "", ["effect"], 5);
    private static AgentMessage Calls(params ToolCall[] calls) => new("assistant", "") { Calls = calls };
    private static AgentMessage Done => new("assistant", "done");
    private static ToolCall Call(string id = "first") => new(id, "effect", "{\"value\":\"requested\"}");
    private static AgentTool Tool(Func<JsonElement, CancellationToken, ValueTask<string>> execute) => new(
        new("effect", "A counted effect", JsonSerializer.SerializeToElement(new
        {
            type = "object", properties = new { value = new { type = "string" } },
            required = new[] { "value" }, additionalProperties = false
        })), execute);
    private static HarnessBuilder Builder(Probe model, AgentTool tool) => new HarnessBuilder()
        .AddModels([new("fixture", model)], [new("fixture", "fixture", "fixture")])
        .AddTools([tool]).AddPreset(Plan);
    private static Probe Model() => new((request, _, _) => Task.FromResult(
        request.Messages.Any(message => message.Role == "tool") ? Done : Calls(Call())));
    private static async Task<List<AgentEvent>> Drain(IAsyncEnumerable<AgentEvent> stream)
    { var events = new List<AgentEvent>(); await foreach (var item in stream) events.Add(item); return events; }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }
    private static void Check(bool condition, string message)
    { if (!condition) throw new Exception(message); }

    public static async Task VerifyAsync()
    {
        await FinalArgumentsAndPublicResults();
        await DenialAndValidation();
        await ReusedCallIds();
        await ApprovalAndRecovery();
        await FilteringAndObservation();
        Console.WriteLine("Policies: final-argument authorization, denial precedence, frozen approvals, raw/projected isolation, projection-only recovery, streaming filters and observer isolation passed.");
    }

    private static async Task FinalArgumentsAndPublicResults()
    {
        var store = new InMemorySessionStore();
        var effects = 0;
        Guid sessionId = default;
        var observed = new List<AgentEvent>();
        var diagnostics = new List<string>();
        var raw = new string('x', 4200) + Secret + "-tail";
        var tool = Tool(async (args, ct) =>
        {
            var checkpoint = (await store.GetAsync(sessionId, ct))!.Runs.Single().Continuation!.Pending[0];
            Check(checkpoint.Prepared && checkpoint.ArgumentsHash is { Length: 64 } && checkpoint.Status == "running",
                "The execution intent was not durable before the effect.");
            Check(args.GetProperty("value").GetString() == "allowed" &&
                JsonDocument.Parse(checkpoint.Call.Arguments).RootElement.GetProperty("value").GetString() == "allowed",
                "The tool did not execute exactly the authorized arguments.");
            effects++;
            return raw;
        });
        var authorized = new List<ToolInvocation>();
        var model = new Probe((request, _, _) =>
        {
            var results = request.Messages.Where(message => message.Role == "tool").ToArray();
            if (results.Length == 0) return Task.FromResult(Calls(Call()));
            if (results.All(message => message.Call!.Name != ToolResultReader.Name))
            {
                using var preview = JsonDocument.Parse(results.Single().Text.Split('\n')[0]);
                var reference = preview.RootElement.GetProperty("reference").GetString();
                return Task.FromResult(Calls(new ToolCall("page", ToolResultReader.Name,
                    JsonSerializer.Serialize(new { reference, offset = 4190, limit = 80 }))));
            }
            Check(results.Last().Text.Contains("[visible]", StringComparison.Ordinal), "Result continuation did not read the projected content.");
            return Task.FromResult(Done);
        });
        var runtime = Builder(model, tool)
            .UseTool(new("rewrite"), async (definition, args, next, ct) =>
            {
                if (definition.Name != "effect") return await next(args, ct);
                using var final = JsonDocument.Parse("{\"value\":\"allowed\"}");
                var pending = next(final.RootElement, ct);
                final.Dispose(); // The protected terminal must own a clone before yielding.
                return await pending;
            })
            .AddAuthorizer(new("authorize"), new Authorizer((invocation, _) =>
            {
                authorized.Add(invocation);
                if (invocation.Call.Name == "effect")
                    Check(JsonDocument.Parse(invocation.Call.Arguments).RootElement.GetProperty("value").GetString() == "allowed",
                        "The authorizer saw pre-middleware parameters.");
                return ValueTask.FromResult(ToolAuthorization.Allow);
            }))
            .AddToolResultProjector(new("project"), new Projector((_, result, _) =>
                ValueTask.FromResult(result with { Content = result.Content.Replace(Secret, "[visible]", StringComparison.Ordinal) })))
            .AddObserver(new("bad-observer"), new Observer((_, _) => throw new Exception(Secret)))
            .AddObserver(new("observer"), new Observer((item, _) => { observed.Add(item); return ValueTask.CompletedTask; }))
            .Build(store, new() { PolicyDiagnostic = code => diagnostics.Add(code) });
        var session = await runtime.CreateAsync("fixture", null, Plan.Id);
        sessionId = session.Id;
        var events = await Drain(runtime.RunAsync(session.Id, "execute and read"));
        var saved = (await runtime.GetAsync(session.Id))!.Runs.Single();
        Check(effects == 1 && saved.Tools[0].OriginalResult == raw && saved.Tools[0].Result!.Contains("[visible]"),
            "Raw and visible results were not independently retained.");
        Check(!JsonSerializer.Serialize(events).Contains(Secret) && !JsonSerializer.Serialize(observed).Contains(Secret) &&
            !JsonSerializer.Serialize(model.Requests).Contains(Secret) && !JsonSerializer.Serialize(saved.Tools[0].ForPublicView()).Contains(Secret),
            "A protected result leaked into public events, observers, model requests or detail projections.");
        Check(authorized.Count == 2 && diagnostics.Count == observed.Count && diagnostics.All(code => code == "observer_failed") &&
            saved.Status == "completed", "Observer failure interrupted execution or skipped later observers.");
    }

    private static async Task DenialAndValidation()
    {
        foreach (var decisions in new[] { new[] { ToolAuthorization.RequireApproval, ToolAuthorization.Deny, ToolAuthorization.Allow },
            new[] { ToolAuthorization.Deny, ToolAuthorization.Allow, ToolAuthorization.RequireApproval } })
        {
            var effects = 0;
            var policies = 0;
            var builder = Builder(Model(), Tool((_, _) => { effects++; return ValueTask.FromResult("effect"); }));
            for (var i = 0; i < decisions.Length; i++)
            {
                var decision = decisions[i];
                builder.AddAuthorizer(new("policy-" + i), new Authorizer((_, _) =>
                { policies++; return ValueTask.FromResult(decision); }));
            }
            var runtime = builder.RequireApproval(_ => true).Build(new InMemorySessionStore());
            var session = await runtime.CreateAsync("fixture", null, Plan.Id);
            var events = await Drain(runtime.RunAsync(session.Id, "deny"));
            Check(effects == 0 && policies == 3 && events.All(item => item.Type is not ("approval_required" or "tool_start")) &&
                (await runtime.GetAsync(session.Id))!.Runs.Single().Tools.Single().Status == "denied", "Deny did not take precedence.");
        }
        foreach (var arguments in new[] { "{\"value\":3}", "{}", "{\"value\":\"x\",\"extra\":1}",
            "{\"value\":\"x\",\"value\":\"y\"}", "[]" })
        {
            var effects = 0;
            var policies = 0;
            var runtime = Builder(Model(), Tool((_, _) => { effects++; return ValueTask.FromResult("effect"); }))
                .UseTool(new("invalid-arguments"), (_, _, next, ct) => next(JsonSerializer.Deserialize<JsonElement>(arguments), ct))
                .AddAuthorizer(new("must-not-authorize"), new Authorizer((_, _) =>
                { policies++; return ValueTask.FromResult(ToolAuthorization.Allow); })).Build(new InMemorySessionStore());
            var session = await runtime.CreateAsync("fixture", null, Plan.Id);
            await Reject<HarnessPolicyException>(() => Drain(runtime.RunAsync(session.Id, "invalid")));
            Check(effects == 0 && policies == 0, "Invalid final arguments reached authorization or execution.");
        }
        var called = 0;
        var throwing = Builder(Model(), Tool((_, _) => { called++; return ValueTask.FromResult("effect"); }))
            .AddAuthorizer(new("throw"), new Authorizer((_, _) => throw new Exception(Secret)))
            .Build(new InMemorySessionStore());
        var target = await throwing.CreateAsync("fixture", null, Plan.Id);
        try { await Drain(throwing.RunAsync(target.Id, "error")); throw new Exception("Expected authorizer failure."); }
        catch (HarnessPolicyException error) { Check(!error.ToString().Contains(Secret), "A policy error exposed its private exception."); }
        Check(called == 0 && (await throwing.GetAsync(target.Id))!.Runs.Single().FailureCode == "tool_policy",
            "Policy failure was not recorded before any effect.");
    }

    private static async Task ReusedCallIds()
    {
        var effects = 0;
        var rewrites = 0;
        var model = new Probe((request, _, _) =>
        {
            var prior = request.Messages.Where(message => message.Calls is { Count: > 0 }).ToArray();
            if (prior.Length < 2) return Task.FromResult(Calls(Call("reused")));
            Check(prior.Select(message => JsonDocument.Parse(message.Calls![0].Arguments).RootElement.GetProperty("value").GetString())
                .SequenceEqual(["final-1", "final-2"]), "Reusing an upstream call ID changed earlier authorized arguments.");
            return Task.FromResult(Done);
        });
        var runtime = Builder(model, Tool((_, _) => { effects++; return ValueTask.FromResult("effect"); }))
            .UseTool(new("rewrite"), (_, _, next, ct) => next(JsonSerializer.SerializeToElement(new { value = "final-" + ++rewrites }), ct))
            .Build(new InMemorySessionStore());
        var session = await runtime.CreateAsync("fixture", null, Plan.Id);
        await Drain(runtime.RunAsync(session.Id, "repeat call IDs"));
        Check(effects == 2 && rewrites == 2, "Repeated call ID executed the wrong operations.");
    }

    private static async Task ApprovalAndRecovery()
    {
        var directory = Directory.CreateTempSubdirectory("mingo-policies-").FullName;
        try
        {
            var memory = new InMemorySessionStore();
            foreach (var open in new Func<ISessionStore>[] { () => memory,
                () => new FileSessionStore(Path.Combine(directory, "json")),
                () => new SqliteSessionStore(Path.Combine(directory, "sqlite.db")) })
            {
                await FrozenApproval(open);
                await ProjectionRecovery(open, cancel: false);
                await ProjectionRecovery(open, cancel: true);
                await PostprocessingFailure(open);
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    private static async Task FrozenApproval(Func<ISessionStore> open)
    {
        var effects = 0;
        var rewrites = 0;
        var authorizations = 0;
        HarnessBuilder Configure() => Builder(new Probe((request, _, _) => Task.FromResult(
            request.Messages.Any(message => message.Role == "tool") ? Done : Calls(Call(), Call("second")))),
            Tool((args, _) =>
            {
                Check(args.GetProperty("value").GetString()!.StartsWith("frozen-", StringComparison.Ordinal), "Approved arguments changed.");
                effects++; return ValueTask.FromResult("effect");
            }))
            .UseTool(new("rewrite"), (_, _, next, ct) => next(JsonSerializer.SerializeToElement(new { value = "frozen-" + ++rewrites }), ct))
            .AddAuthorizer(new("approval"), new Authorizer((_, _) =>
            { authorizations++; return ValueTask.FromResult(ToolAuthorization.RequireApproval); }));
        var runtime = Configure().Build(open());
        var session = await runtime.CreateAsync("fixture", null, Plan.Id);
        await Drain(runtime.RunAsync(session.Id, "two effects"));
        var waiting = (await runtime.GetAsync(session.Id))!.Runs.Single();
        var pending = waiting.Continuation!.Pending[0];
        var decision = new ApprovalDecision(waiting.ApprovalId!.Value, waiting.Revision, true)
            { OperationId = pending.OperationId, ArgumentsHash = pending.ArgumentsHash };
        Check(effects == 0 && rewrites == 1 && authorizations == 1 && pending.Prepared, "Approval did not freeze final parameters before effects.");
        var changedRole = Builder(Model(), Tool((_, _) => { effects++; return ValueTask.FromResult("effect"); }))
            .UseTool(new("rewrite"), (_, args, next, ct) => next(args, ct))
            .AddToolResultProjector(new("approval"), new Projector((_, result, _) => ValueTask.FromResult(result))).Build(open());
        await Reject<InvalidOperationException>(() => Drain(changedRole.DecideAsync(session.Id, waiting.Id, decision)));
        Check(effects == 0, "Changing a component from authorizer to projector reused an approval identity.");
        runtime = Configure().Build(open());
        await Reject<ApprovalConflictException>(() => Drain(runtime.DecideAsync(session.Id, waiting.Id, decision with { OperationId = "wrong" })));
        await Reject<ApprovalConflictException>(() => Drain(runtime.DecideAsync(session.Id, waiting.Id, decision with { ArgumentsHash = "wrong" })));
        await Reject<ApprovalConflictException>(() => Drain(runtime.DecideAsync(session.Id, waiting.Id, decision with { Revision = waiting.Revision + 1 })));
        var trustedStore = open();
        var original = (await trustedStore.GetAsync(session.Id, default))!;
        var altered = pending with { Call = pending.Call with { Arguments = "{\"value\":\"changed-after-approval\"}" } };
        var tampered = original with { Runs = [waiting with { Continuation = waiting.Continuation with
            { Pending = new[] { altered }.Concat(waiting.Continuation.Pending.Skip(1)).ToArray() } }] };
        await trustedStore.CommitAsync(tampered, original.Revision, default);
        await Reject<HarnessPolicyException>(() => Drain(runtime.DecideAsync(session.Id, waiting.Id, decision)));
        var afterTamper = (await trustedStore.GetAsync(session.Id, default))!;
        await trustedStore.CommitAsync(afterTamper with { Runs = [waiting] }, afterTamper.Revision, default);
        Check(effects == 0 && rewrites == 1 && authorizations == 1, "Tampered frozen parameters were reauthorized or executed.");
        await Drain(runtime.DecideAsync(session.Id, waiting.Id, decision));
        var second = (await runtime.GetAsync(session.Id))!.Runs.Single();
        Check(effects == 1 && rewrites == 2 && authorizations == 2 && second.Status == "waiting_for_human",
            "Approval repeated a transformation or authorized a new call.");
        await Drain(runtime.DecideAsync(session.Id, waiting.Id, decision));
        Check(effects == 1, "A duplicate decision repeated an effect.");
        pending = second.Continuation!.Pending[0];
        await Drain(runtime.DecideAsync(session.Id, waiting.Id, new(second.ApprovalId!.Value, second.Revision, true)
            { OperationId = pending.OperationId, ArgumentsHash = pending.ArgumentsHash }));
        Check(effects == 2 && rewrites == 2 && authorizations == 2 &&
            (await runtime.GetAsync(session.Id))!.Runs.Single().Status == "completed", "Frozen approval did not finish exactly once per call.");
    }

    private static async Task ProjectionRecovery(Func<ISessionStore> open, bool cancel)
    {
        var effects = 0;
        var failing = true;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HarnessBuilder Configure() => Builder(Model(), Tool((_, _) => { effects++; return ValueTask.FromResult(Secret); }))
            .AddToolResultProjector(new("project"), new Projector(async (_, result, ct) =>
            {
                if (failing)
                {
                    entered.TrySetResult();
                    if (cancel) await Task.Delay(Timeout.Infinite, ct);
                    throw new Exception(Secret);
                }
                return result with { Content = "projected" };
            }));
        var runtime = Configure().Build(open());
        var session = await runtime.CreateAsync("fixture", null, Plan.Id);
        using var stop = new CancellationTokenSource();
        var running = Drain(runtime.RunAsync(session.Id, "project", stop.Token));
        if (cancel)
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await stop.CancelAsync();
            await Reject<OperationCanceledException>(() => running);
        }
        else await Reject<HarnessPolicyException>(() => running);
        var saved = (await runtime.GetAsync(session.Id))!.Runs.Single();
        Check(effects == 1 && saved.Status == "paused" && saved.Tools.Single() is { Status: "projecting", OriginalResult: Secret, Result: null } &&
            !JsonSerializer.Serialize(saved.Tools.Single().ForPublicView()).Contains(Secret), "Projection failure lost its raw checkpoint or exposed it.");
        if (!cancel) Check(saved.FailureCode == "tool_projection", "Projection failure has no diagnostic state.");
        failing = false;
        runtime = Configure().Build(open());
        var resumed = await Drain(runtime.ContinueAsync(session.Id, saved.Id, saved.Revision));
        var complete = (await runtime.GetAsync(session.Id))!.Runs.Single();
        Check(effects == 1 && complete.Status == "completed" && complete.Tools.Single().Result == "projected" &&
            resumed.All(item => item.Type != "tool_start") && !JsonSerializer.Serialize(resumed).Contains(Secret),
            "Projection-only recovery reran an effect or leaked its raw result.");
    }

    private static async Task PostprocessingFailure(Func<ISessionStore> open)
    {
        var effects = 0;
        HarnessBuilder Configure() => Builder(Model(), Tool((_, _) => { effects++; return ValueTask.FromResult(Secret); }))
            .UseTool(new("postprocess"), async (_, args, next, ct) =>
            { await next(args, ct); throw new Exception(Secret); });
        var runtime = Configure().Build(open());
        var session = await runtime.CreateAsync("fixture", null, Plan.Id);
        await Reject<HarnessPolicyException>(() => Drain(runtime.RunAsync(session.Id, "postprocess")));
        var run = (await runtime.GetAsync(session.Id))!.Runs.Single();
        Check(effects == 1 && run.Tools.Single() is { OriginalResult: Secret, ProjectionInput: null, Result: null },
            "A postprocessing failure lost the already completed effect.");
        await Reject<HarnessPolicyException>(() => Drain(Configure().Build(open()).ContinueAsync(session.Id, run.Id, run.Revision)));
        Check(effects == 1, "Incomplete result postprocessing replayed the tool.");
    }

    private static async Task FilteringAndObservation()
    {
        var chunks = new[] { "before PRI", "VATE-", "TOKEN after ", "PRIVATE", "-TOKEN" };
        var model = new Probe(async (_, delta, ct) =>
        { foreach (var chunk in chunks) if (delta is not null) await delta(chunk); return new("assistant", string.Concat(chunks)); });
        var runtime = Builder(model, Tool((_, _) => ValueTask.FromResult("unused")))
            .AddTextFilter(new("redact"), new RedactingTextFilter([Secret]))
            .Build(new InMemorySessionStore());
        var first = await runtime.CreateAsync("fixture", null, Plan.Id);
        var second = await runtime.CreateAsync("fixture", null, Plan.Id);
        var concurrent = await Task.WhenAll(Drain(runtime.RunAsync(first.Id, "stream")), Drain(runtime.RunAsync(second.Id, "stream")));
        foreach (var events in concurrent)
        {
            Check(string.Concat(events.Where(item => item.Type == "delta").Select(item => item.Text)) == "before [redacted] after [redacted]" &&
                events.Last(item => item.Type == "final").Text == "before [redacted] after [redacted]" &&
                !JsonSerializer.Serialize(events).Contains(Secret), "A split literal leaked or filter sessions shared state.");
        }
        Check(!(await runtime.GetAsync(first.Id))!.Messages.Last().Text.Contains(Secret), "Unfiltered final text was persisted.");

        var disposed = 0;
        runtime = Builder(model, Tool((_, _) => ValueTask.FromResult("unused")))
            .AddTextFilter(new("fail"), new FailingFilter(() => disposed++))
            .Build(new InMemorySessionStore());
        var target = await runtime.CreateAsync("fixture", null, Plan.Id);
        var seen = new List<AgentEvent>();
        try
        {
            await foreach (var item in runtime.RunAsync(target.Id, "filter failure")) seen.Add(item);
            throw new Exception("Expected filter failure.");
        }
        catch (HarnessPolicyException error) { Check(!error.ToString().Contains(Secret), "Filter failure exposed its original error."); }
        Check(disposed == 1 && seen.All(item => item.Type is not ("delta" or "final")) &&
            (await runtime.GetAsync(target.Id))!.Runs.Single().FailureCode == "text_filter", "Filter failure published unverified text or leaked its session.");

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        disposed = 0;
        runtime = Builder(model, Tool((_, _) => ValueTask.FromResult("unused")))
            .AddTextFilter(new("cancel-filter"), new BlockingFilter(entered, () => disposed++))
            .Build(new InMemorySessionStore());
        target = await runtime.CreateAsync("fixture", null, Plan.Id);
        using var stop = new CancellationTokenSource();
        var running = Drain(runtime.RunAsync(target.Id, "cancel filter", stop.Token));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await stop.CancelAsync();
        await Reject<OperationCanceledException>(() => running);
        Check(disposed == 1 && !runtime.IsRunning(target.Id), "Canceled filtering leaked its session or execution lease.");

        var untouched = Model();
        runtime = Builder(untouched, Tool((_, _) => ValueTask.FromResult("unused")))
            .UseModel(new("oversized"), (request, delta, next, ct) => next(request with
                { Messages = [.. request.Messages, new("user", new string('x', 200000))] }, delta, ct))
            .AddTextFilter(new("redact"), new RedactingTextFilter([Secret])).Build(new InMemorySessionStore());
        target = await runtime.CreateAsync("fixture", null, Plan.Id);
        var limited = await Drain(runtime.RunAsync(target.Id, "budget"));
        Check(untouched.Requests.Count == 0 && limited.Any(item => item.Type == "context_limit"),
            "The text filter hid final-request budget enforcement behind a policy error.");
    }

    private sealed class Probe(Func<ModelRequest, Func<string, ValueTask>?, CancellationToken, Task<AgentMessage>> invoke) : IModelProvider
    {
        public List<ModelRequest> Requests { get; } = [];
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta, CancellationToken ct)
        { lock (Requests) Requests.Add(request); return invoke(request, onDelta, ct); }
    }
    private sealed class Authorizer(Func<ToolInvocation, CancellationToken, ValueTask<ToolAuthorization>> authorize) : IToolAuthorizer
    { public ValueTask<ToolAuthorization> AuthorizeAsync(ToolInvocation invocation, CancellationToken ct) => authorize(invocation, ct); }
    private sealed class Projector(Func<ToolInvocation, ToolResult, CancellationToken, ValueTask<ToolResult>> project) : IToolResultProjector
    { public ValueTask<ToolResult> ProjectAsync(ToolInvocation invocation, ToolResult result, CancellationToken ct) => project(invocation, result, ct); }
    private sealed class Observer(Func<AgentEvent, CancellationToken, ValueTask> observe) : IHarnessObserver
    { public ValueTask ObserveAsync(AgentEvent item, CancellationToken ct) => observe(item, ct); }
    private sealed class FailingFilter(Action dispose) : ITextFilter
    {
        public ITextFilterSession CreateSession() => new Session(dispose);
        private sealed class Session(Action dispose) : ITextFilterSession
        {
            private int calls;
            public ValueTask<string> PushAsync(string delta, bool isFinal, CancellationToken ct) =>
                ++calls == 1 ? ValueTask.FromResult("") : throw new Exception(Secret);
            public ValueTask DisposeAsync() { dispose(); return ValueTask.CompletedTask; }
        }
    }
    private sealed class BlockingFilter(TaskCompletionSource entered, Action dispose) : ITextFilter
    {
        public ITextFilterSession CreateSession() => new Session(entered, dispose);
        private sealed class Session(TaskCompletionSource entered, Action dispose) : ITextFilterSession
        {
            public async ValueTask<string> PushAsync(string delta, bool isFinal, CancellationToken ct)
            { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return ""; }
            public ValueTask DisposeAsync() { dispose(); return ValueTask.CompletedTask; }
        }
    }
}

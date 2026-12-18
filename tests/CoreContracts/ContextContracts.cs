using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;

internal static class ContextContracts
{
    private static void Budget_RespectsInputCapAndProtectsSummary()
    {
        var limits = ModelContextLimits.Resolve(new(8192, 512), new(16384, 4096)
            { MaxInputTokens = 2048, MaxOutputTokens = 8192, SafetyMarginTokens = 100 });
        var request = new ModelRequest(Guid.NewGuid(), "rules", [
            new("user", "critical summary") { PreserveInContext = true },
            new("user", new string('x', 9000)), new("assistant", "old"), new("user", "current")], []);
        var result = ContextProjector.Project(request, limits, 3);
        Require(result.Diagnostics.After.InputLimit == 1948 && !result.Diagnostics.After.Exceeded,
            "Independent input cap or margin was lost.");
        Require(result.Request.Messages.Select(m => m.Text).SequenceEqual(new[] { "critical summary", "current" }),
            "Pruning discarded the summary or kept an overflowing historical turn.");
        using var http = new HttpClient();
        var factory = new MinGo.Agents.Providers.ProtocolModelProvider("test", http,
            new Dictionary<string, MinGo.Agents.Providers.ModelRoute> { ["m"] = new("chat",
                [new("chat", ContextWindow: 8192, MaxOutputTokens: 32768) { MaxInputTokens = 6000 }]) },
            () => null, (_, _) => new Uri("https://example.invalid"), false, false, null, "max_tokens");
        var bound = factory.BindRoute("m", null, false).Provider.ContextLimits!;
        Require(bound.ReservedOutputTokens == 2048 && bound.MaxOutputTokens == 32768 && bound.MaxInputTokens == 6000,
            "Model output capability became mandatory output reservation.");
    }

    private static async Task WindowSelection_DoesNotReserveModelMaximumOutput()
    {
        foreach (var window in new[] { 8000, 16000, 64000, 1000000 })
        {
            var provider = new WindowProbe();
            var runtime = AgentRuntime.CreateDirect(new InMemorySessionStore(), [new("fake", provider)], [new("fake", "fake", "fake")],
                tools: [], harnesses: [new("general", "General", "rules", [], 0)]);
            var session = await runtime.CreateAsync("fake", null, "general");
            var configured = (await runtime.ConfigureContextWindowAsync(session.Id, window))!;
            var expectedOutput = Math.Min(4096, window / 4);
            Require(configured.ContextLimits == new ModelContextLimits(window, expectedOutput), "Window selection used model maximum output.");
            var budget = (await runtime.GetContextAsync(session.Id))!.Projection.Before;
            Require(budget.InputLimit == window - expectedOutput - Math.Min(2048, window / 20) && !budget.Exceeded,
                "Window selection left no usable input room.");
            await Drain(runtime.RunAsync(session.Id, "hello"));
            Require(provider.Requests.Single().MaxOutputTokens == expectedOutput &&
                (await runtime.GetAsync(session.Id))!.Runs.Single().Status == "completed", "Small-window run could not start or output parameter mismatched.");
            await Reject<ArgumentException>(() => runtime.ConfigureContextAsync(session.Id, new(window, window - 1)));
        }
    }

    private sealed class WindowProbe : IModelProvider
    {
        public ModelContextLimits ContextLimits => new(1000000, 4096) { MaxOutputTokens = 64000, SafetyMarginTokens = 2048 };
        public List<ModelRequest> Requests { get; } = [];
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct)
        { Requests.Add(request); return Task.FromResult(new AgentMessage("assistant", "ok")); }
    }

    public static async Task VerifyAsync()
    {
        Budget_RespectsInputCapAndProtectsSummary();
        await WindowSelection_DoesNotReserveModelMaximumOutput();
        var full = new string('x', 14000) + "END";
        var call = new ToolCall("saved", "large", "{}");
        AgentMessage[] evidence = [new("tool", full, call)];
        var reader = ToolResultReader.Create(() => evidence);
        var tail = await reader.Execute(JsonSerializer.SerializeToElement(new { reference = "saved", offset = 14000 }), default);
        Require(JsonDocument.Parse(tail).RootElement.GetProperty("text").GetString() == "END", "Tail read failed.");
        await Reject<ArgumentException>(async () => { await reader.Execute(JsonSerializer.SerializeToElement(new { reference = "other" }), default); });
        await Reject<ArgumentOutOfRangeException>(() => Task.FromResult(ToolResultReader.Read(full, "saved", -1)));

        var request = new ModelRequest(Guid.NewGuid(), "keep rules", [
            new("user", new string('h', 14000)),
            new("assistant", "") { Calls = [call] }, evidence[0], new("assistant", "old answer"),
            new("user", "current task")], [reader.Definition]);
        var projection = ContextProjector.Project(request, new(2048, 256), 4);
        Require(!projection.Diagnostics.After.Exceeded && projection.Request.Messages.Single().Text == "current task" &&
            projection.Request.SystemPrompt == "keep rules" && request.Messages.Count == 5 && evidence[0].Text == full &&
            projection.Diagnostics.Messages.Count(m => m.Removed) == 4, "Historical turn pruning changed evidence or current input.");
        var overflow = ContextProjector.Project(request with { Messages = [new("user", full)] }, new(1024, 256), 0);
        Require(overflow.Diagnostics.After.Exceeded && overflow.Request.Messages.Single().Text == full, "Current turn was silently discarded.");

        var provider = new Probe([
            new("assistant", "") { Calls = [call] },
            new("assistant", "") { Calls = [new("read", ToolResultReader.Name, "{\"reference\":\"saved\",\"offset\":14000}")] },
            new("assistant", "finished")]);
        var count = 0;
        var large = new AgentTool(new("large", "large output", JsonSerializer.SerializeToElement(new { type = "object" })),
            (_, _) => { count++; return ValueTask.FromResult(full); });
        var tools = new Dictionary<string, AgentTool> { ["large"] = large };
        var first = new AgentLoop(provider, new("fake", "fake", "fake"));
        await Drain(first.RunAsync(new(Guid.NewGuid(), [new("user", "read")], tools), new() { MaxToolRounds = 1, PauseAtBudget = true }));
        var persisted = JsonSerializer.Serialize(first.Snapshot.Progress);
        var restored = JsonSerializer.Deserialize<ToolContinuation>(persisted)!;
        var resumed = new AgentLoop(provider, new("fake", "fake", "fake"));
        await Drain(resumed.RunAsync(new(Guid.NewGuid(), [], tools), new() { MaxToolRounds = 3 }, resume: new(restored)));
        Require(count == 1 && resumed.Snapshot.Result?.Output == "finished" &&
            provider.Requests[1].Messages.Single(m => m.Role == "tool").Text.Length < full.Length &&
            provider.Requests[2].Messages.Any(m => m.Role == "tool" && m.Text.Contains("END")), "Resume re-executed a tool or lost bounded result access.");

        var folder = Path.Combine(Path.GetTempPath(), "mingo-context-" + Guid.NewGuid().ToString("N"));
        try
        {
            AgentRuntime Runtime() => AgentRuntime.CreateDirect(new FileSessionStore(folder), [new("fake", new Probe([new("assistant", "ok")]))],
                [new("fake", "fake", "fake")], tools: [], harnesses: [new("general", "General", "", [], 0)]);
            var runtime = Runtime();
            var session = await runtime.CreateAsync("fake", null, "general");
            await runtime.ConfigureContextAsync(session.Id, new(2048, 256));
            await Reject<ArgumentException>(() => runtime.ConfigureContextAsync(session.Id, new(2048, 2048)));
            var reopened = Runtime();
            await Drain(reopened.RunAsync(session.Id, "hello"));
            var saved = (await Runtime().GetAsync(session.Id))!;
            Require(saved.ContextLimits == new ModelContextLimits(2048, 256) &&
                saved.Runs.Single().ModelCalls.Single().ContextProjection?.After.WindowTokens == 2048,
                "Budget or diagnostics did not survive store reopen.");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        var switchStore = new InMemorySessionStore();
        var switching = AgentRuntime.CreateDirect(switchStore, [new("fake", new Probe([new("assistant", "ok")]))],
            [new("a", "fake", "a") { ReasoningEfforts = ["high"] }, new("b", "fake", "b")],
            tools: [], harnesses: [new("general", "General", "", [], 0)]);
        var switchSession = await switching.CreateAsync("a", null, "general", reasoningEffort: "high");
        await switching.ConfigureContextAsync(switchSession.Id, new(2048, 256));
        var switched = await switching.ConfigureModelAsync(switchSession.Id, "b", null);
        Require(switched!.ModelId == "b" && switched.ContextLimits is null && switched.ReasoningEffort is null, "Model settings leaked to another model.");
        switched = await switching.ConfigureModelAsync(switchSession.Id, "a", null);
        Require(switched!.ReasoningEffort == "high" && switched.ContextLimits == new ModelContextLimits(2048, 256), "Returning to model lost its preferences.");
        await Reject<ArgumentException>(() => switching.ConfigureModelAsync(switchSession.Id, "missing", null));
        await Reject<ArgumentException>(() => switching.ConfigureModelAsync(switchSession.Id, "b", "high"));
        Require((await switching.GetAsync(switchSession.Id))!.ModelId == "a", "Rejected selection changed the session.");
        var pending = (await switching.GetAsync(switchSession.Id))!;
        await switchStore.CommitAsync(pending with { Runs = [new(Guid.NewGuid(), "a", "task", DateTimeOffset.UtcNow, "paused", [])] }, pending.Revision, default);
        await Reject<SessionBusyException>(() => switching.ConfigureModelAsync(switchSession.Id, "b", null));

        var workspaceId = Guid.NewGuid();
        var workspaceCalls = 0;
        var workspaceTool = new AgentTool(new("workspace_read", "bound workspace read", JsonSerializer.SerializeToElement(new { type = "object" })),
            (_, _) => { workspaceCalls++; return ValueTask.FromResult("bound evidence"); });
        foreach (var mode in new[] { "unbound", "disabled", "enabled", "restored" })
        {
            var workspaceProvider = new Probe([new("assistant", "") { Calls = [new("workspace", "workspace_read", "{}")] }, new("assistant", "ok")]);
            var workspaceRuntime = AgentRuntime.CreateDirect(new InMemorySessionStore(), [new("fake", workspaceProvider)], [new("a", "fake", "a")],
                tools: [], harnesses: [new("coding", "Coding", "", ["workspace_read"], 2)],
                options: new() { WorkspaceTools = id => id == workspaceId && mode != "disabled" ? [workspaceTool] : [] });
            var ws = await workspaceRuntime.CreateAsync("a", null, "coding", mode == "unbound" ? null : workspaceId);
            await Drain(workspaceRuntime.RunAsync(ws.Id, "read"));
            var execution = (await workspaceRuntime.GetAsync(ws.Id))!.Runs.Single().Tools.Single();
            Require(execution.Status == (mode is "enabled" or "restored" ? "completed" : "failed"), "Workspace authorization fell back or ignored disabled state.");
        }
        Require(workspaceCalls == 2, "Unavailable workspace tool executed.");

        var blocking = new BlockingModel();
        var busyRuntime = AgentRuntime.CreateDirect(new InMemorySessionStore(), [new("fake", blocking)],
            [new("a", "fake", "a"), new("b", "fake", "b")], tools: [], harnesses: [new("general", "General", "", [], 0)]);
        var busySession = await busyRuntime.CreateAsync("a", null, "general");
        var activeRun = Task.Run(() => Drain(busyRuntime.RunAsync(busySession.Id, "hold")));
        try {
            await blocking.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Reject<SessionBusyException>(() => busyRuntime.ConfigureModelAsync(busySession.Id, "b", null));
        } finally { blocking.Release.TrySetResult(); await activeRun.WaitAsync(TimeSpan.FromSeconds(5)); }
        Require((await busyRuntime.GetAsync(busySession.Id))!.Runs.Single().ModelId == "a", "Running model snapshot changed.");

        foreach (var excessive in new[] { false, true })
        {
            var upstream = new Probe([new("assistant", "ok")]);
            var runtime = new HarnessBuilder().AddModels([new("fake", upstream)], [new("fake", "fake", "fake")])
                .AddPreset(new("general", "General", "base", [], 0))
                .UseModel((request, delta, next, ct) => next(request with {
                    SystemPrompt = excessive ? new string('z', 10000) : "middleware marker" }, delta, ct))
                .Build(new InMemorySessionStore());
            var session = await runtime.CreateAsync("fake", null, "general");
            await runtime.ConfigureContextAsync(session.Id, new(2048, 256));
            await Drain(runtime.RunAsync(session.Id, "hello"));
            var saved = (await runtime.GetAsync(session.Id))!.Runs.Single().ModelCalls.Single();
            Require(excessive
                ? upstream.Requests.Count == 0 && saved.Status == "context_limit" && saved.ContextProjection!.After.Exceeded
                : upstream.Requests.Single().SystemPrompt == "middleware marker" &&
                    saved.ContextProjection!.SystemPreview == "middleware marker", "Final middleware request bypassed inspection or budget.");
        }
        Console.WriteLine("Context: bounded reads, inaccessible references, durable continuation, complete-turn pruning, current-turn protection, persisted budgets/diagnostics and final middleware preflight");
    }
    private static async Task Drain<T>(IAsyncEnumerable<T> stream) { await foreach (var _ in stream) { } }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
    private sealed class Probe(AgentMessage[] replies) : IModelProvider
    {
        private int index;
        public List<ModelRequest> Requests { get; } = [];
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct)
        {
            Requests.Add(request);
            var reply = replies[index++];
            if (reply.Calls?.FirstOrDefault()?.Name == ToolResultReader.Name)
            {
                var snippet = request.Messages.Last(m => m.Role == "tool").Text.Split('\n')[0];
                var reference = JsonDocument.Parse(snippet).RootElement.GetProperty("reference").GetString();
                reply = reply with { Calls = [reply.Calls[0] with { Arguments = JsonSerializer.Serialize(new { reference, offset = 14000 }) }] };
            }
            return Task.FromResult(reply);
        }
    }
    private sealed class BlockingModel : IModelProvider
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct)
        { Entered.TrySetResult(); await Release.Task.WaitAsync(ct); return new("assistant", "ok"); }
    }
}

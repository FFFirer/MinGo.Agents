using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;

internal static class ContextContracts
{
    public static async Task VerifyAsync()
    {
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
            AgentRuntime Runtime() => new(new FileSessionStore(folder), [new("fake", new Probe([new("assistant", "ok")]))],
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
        var switching = new AgentRuntime(switchStore, [new("fake", new Probe([new("assistant", "ok")]))],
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
}

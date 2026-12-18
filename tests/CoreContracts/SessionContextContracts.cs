using MinGo.Agents.Core;
using MinGo.Agents.Harness;
using System.Text.Json;

internal static class SessionContextContracts
{
    public static async Task VerifyAsync()
    {
        await Compress_PersistsSummaryAndUsesItOnNextTurn();
        await Compress_FailurePreservesOriginalContext();
        await Compress_BlocksConcurrentChanges();
        await Compression_TruncationRetriesOnceAndPreservesHistory();
        await AutoCompression_RespectsSessionPolicyAndPersistsUsage();
        await Compression_CancellationPreservesHistory();
        await AutoCompression_StopsOnFailureAndSkipsOversizedCurrentInput();
        await Compression_ChecksMiddlewareAndSerializesEvidence();
        Console.WriteLine("Session context: persisted summary, preserved transcript, next-request replay, atomic failure and concurrent exclusion");
    }

    private static AgentRuntime Runtime(ISessionStore store, IModelProvider provider) => AgentRuntime.CreateDirect(store,
        [new("fake", provider)], [new("fake", "fake", "fake")], tools: [],
        harnesses: [new("general", "General", "keep project rules", [], 0)]);

    private static async Task<AgentSession> Seed(AgentRuntime runtime, ISessionStore store)
    {
        var session = await runtime.CreateAsync("fake", null, "general");
        return await store.CommitAsync(session with { Messages = [
            new("user", "early goal " + new string('x', 1800)), new("assistant", "early answer"),
            new("user", "recent request"), new("assistant", "recent answer")] }, session.Revision, default);
    }

    private static async Task Compress_PersistsSummaryAndUsesItOnNextTurn()
    {
        var folder = Path.Combine(Path.GetTempPath(), "mingo-summary-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FileSessionStore(folder);
            var provider = new Probe("goal and decisions");
            var runtime = Runtime(store, provider);
            var original = await Seed(runtime, store);
            var before = (await runtime.GetContextAsync(original.Id))!;
            var compressed = (await runtime.CompressContextAsync(original.Id))!;
            Require(JsonSerializer.Serialize(compressed.Messages) == JsonSerializer.Serialize(original.Messages), "Compression changed the transcript.");
            Require(compressed.ContextSummary is { MessageCount: 2, Text: "goal and decisions" }, "Wrong summary boundary.");
            Require(provider.Requests.Single().Tools.Count == 0 && provider.Requests.Single().Messages.Single().Text.Contains("early goal"), "Summary did not consume old material or exposed tools.");
            var reopened = Runtime(new FileSessionStore(folder), provider);
            var after = (await reopened.GetContextAsync(original.Id))!;
            Require(after.Projection.Before.EstimatedInputTokens < before.Projection.Before.EstimatedInputTokens && !after.CanCompress,
                "Snapshot did not reflect compression.");
            Require(after.Summary == compressed.ContextSummary, "Summary did not survive reopening storage.");
            await Drain(reopened.RunAsync(original.Id, "next request"));
            var request = provider.Requests.Last();
            Require(request.SystemPrompt == "keep project rules" && request.Messages.Any(m => m.Text.Contains("goal and decisions")) &&
                request.Messages.Any(m => m.Text == "recent request") && request.Messages.Any(m => m.Text == "next request") &&
                request.Messages.All(m => !m.Text.Contains("early goal")), "Next turn ignored summary or lost recent context.");
            var second = Runtime(new FileSessionStore(folder), new Probe("updated"));
            await second.CompressContextAsync(original.Id);
            var failed = Runtime(new FileSessionStore(folder), new Probe(""));
            await Drain(second.RunAsync(original.Id, "another request"));
            try { await failed.CompressContextAsync(original.Id); throw new Exception("Empty summary accepted."); }
            catch (InvalidOperationException) { }
            var history = (await Runtime(new FileSessionStore(folder), provider).GetContextAsync(original.Id))!;
            Require(history.Operations.Count == 3 && history.Operations[0].Summary == compressed.ContextSummary &&
                history.Operations[1].Summary is { MessageCount: 4, Text: "updated" } &&
                history.Summary == history.Operations[1].Summary &&
                history.Operations[2] is { Status: "failed", Summary: null } &&
                history.LastOperation?.Id == history.Operations[2].Id, "Compression history lost a summary or reused it on failure.");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    private static async Task Compress_FailurePreservesOriginalContext()
    {
        foreach (var reply in new[] { "", new string('z', 6000) })
        {
            var store = new InMemorySessionStore();
            var runtime = Runtime(store, new Probe(reply));
            var original = await Seed(runtime, store);
            try { await runtime.CompressContextAsync(original.Id); throw new Exception("Invalid compression committed."); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { }
            var saved = (await runtime.GetAsync(original.Id))!;
            Require(saved.Revision == original.Revision + 1 && saved.ContextOperations.Single().Status == "failed" && saved.ContextSummary is null && JsonSerializer.Serialize(saved.Messages) == JsonSerializer.Serialize(original.Messages),
                "Failed compression mutated persistent context.");
        }
    }

    private static async Task Compress_BlocksConcurrentChanges()
    {
        var store = new InMemorySessionStore();
        var provider = new BlockingProbe();
        var runtime = Runtime(store, provider);
        var original = await Seed(runtime, store);
        var pending = runtime.CompressContextAsync(original.Id);
        await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Require(!(await runtime.GetContextAsync(original.Id))!.CanCompress, "Snapshot allowed parallel compression.");
            try { await runtime.ConfigureContextAsync(original.Id, new(4096, 512)); throw new Exception("Concurrent mutation allowed."); }
            catch (SessionBusyException) { }
        }
        finally { provider.Release.TrySetResult(); }
        await pending;
    }

    private static async Task AutoCompression_RespectsSessionPolicyAndPersistsUsage()
    {
        foreach (var enabled in new[] { true, false })
        {
            var store = new InMemorySessionStore();
            var provider = new Probe("goals retained");
            var runtime = Runtime(store, provider);
            var session = await Seed(runtime, store);
            session = await store.CommitAsync(session with { Messages = [new("user", new string('x', 9000)),
                new("assistant", "old"), new("user", "recent"), new("assistant", "recent answer")] }, session.Revision, default);
            await runtime.ConfigureContextAsync(session.Id, new(2048, 256));
            await runtime.ConfigureAutoContextAsync(session.Id, enabled);
            var events = new List<AgentEvent>();
            await foreach (var item in runtime.RunAsync(session.Id, "next")) events.Add(item);
            var saved = (await runtime.GetAsync(session.Id))!;
            Require(saved.AutoCompressContext == enabled && saved.Messages.Count == (enabled ? 6 : 4), "Auto policy or transcript changed.");
            Require(saved.ContextOperations.Count == (enabled ? 1 : 0), "Automatic compression ignored policy.");
            if (!enabled)
            {
                Require(events.Any(e => e.Type == "context_limit"), "Disabled auto compression silently discarded history.");
                continue;
            }
            var operation = saved.ContextOperations.Single();
            Require(operation.Reason == "threshold" && operation.Status == "completed" && operation.AfterTokens < operation.BeforeTokens &&
                operation.Calls.All(c => c.Purpose == "compaction" && c.Usage?.Input == 100 && c.Usage.Output == 20), "Summary usage or result missing.");
            Require(events.Any(e => e.Type == "context_compression_completed" && e.ContextOperation?.Id == operation.Id) &&
                provider.Requests.Last().Messages.Any(m => m.Text.Contains("goals retained")), "SDK omitted compression event or next request summary.");
            var usage = await new MinGo.Agents.Hosting.UsageQueries(new(store)).QueryAsync(DateTimeOffset.UtcNow.AddHours(-1),
                DateTimeOffset.UtcNow.AddHours(1), null, null, session.Id, TimeZoneInfo.Utc, null, 0, default);
            var report = JsonSerializer.SerializeToElement(usage);
            Require(report.GetProperty("callCount").GetInt32() == operation.Calls.Count + 1 &&
                report.GetProperty("summary").GetProperty("compactions").GetInt32() == 1, "Usage queries omitted compaction work.");
            var json = JsonSerializer.Serialize(saved);
            Require(JsonSerializer.Deserialize<AgentSession>(json)!.ContextOperations.Single().Calls.Count == operation.Calls.Count,
                "Compression ledger cannot roundtrip.");
        }
    }

    private static async Task Compression_CancellationPreservesHistory()
    {
        var store = new InMemorySessionStore();
        var provider = new BlockingProbe();
        var runtime = Runtime(store, provider);
        var original = await Seed(runtime, store);
        using var cancellation = new CancellationTokenSource();
        var pending = runtime.CompressContextAsync(original.Id, cancellation.Token);
        await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        try { await pending; throw new Exception("Cancelled compression succeeded."); }
        catch (OperationCanceledException) { }
        var saved = (await runtime.GetAsync(original.Id))!;
        Require(saved.ContextSummary is null && JsonSerializer.Serialize(saved.Messages) == JsonSerializer.Serialize(original.Messages) &&
            saved.ContextOperations.Single().Status == "cancelled" && saved.ContextOperations.Single().Calls.Single().Status == "cancelled",
            "Cancellation lost transcript or attempt accounting.");
        Require(!runtime.IsRunning(original.Id), "Cancellation leaked the operation lease.");
    }

    private static async Task Compression_ChecksMiddlewareAndSerializesEvidence()
    {
        foreach (var overflow in new[] { false, true })
        {
            var store = new InMemorySessionStore();
            var provider = new Probe("short factual summary");
            var runtime = new HarnessBuilder().AddModels([new("fake", provider)], [new("fake", "fake", "fake")])
                .AddPreset(new("general", "General", "", [], 0))
                .UseModel((request, delta, next, ct) => next(overflow ? request with { SystemPrompt = new string('z', 20000) } : request, delta, ct))
                .Build(store);
            var original = await Seed(runtime, store);
            original = await store.CommitAsync(original with { Messages = original.Messages.Select((m, i) => i == 0 ? m with {
                Attachments = [AgentAttachment.FromBytes("notes.txt", System.Text.Encoding.UTF8.GetBytes("attachment conclusion"))],
                Calls = [new("evidence-id", "read_file", "{\"path\":\"sample.cs\"}")] } : m).ToArray() }, original.Revision, default);
            await runtime.ConfigureContextAsync(original.Id, new(2048, 256));
            if (overflow)
            {
                try { await runtime.CompressContextAsync(original.Id); throw new Exception("Middleware bypassed summary budget."); }
                catch (ArgumentException) { }
                Require(provider.Requests.Count == 0 && (await runtime.GetAsync(original.Id))!.ContextSummary is null,
                    "Overflowing middleware request reached provider or committed summary.");
            }
            else
            {
                await runtime.CompressContextAsync(original.Id);
                var material = string.Join("", provider.Requests.SelectMany(r => r.Messages).Select(m => m.Text));
                Require(material.Contains("read_file") && material.Contains("sample.cs") && material.Contains("evidence-id") &&
                    material.Contains("notes.txt") && material.Contains("attachment conclusion"), "Compression omitted tool or attachment material.");
            }
        }
    }

    private static async Task AutoCompression_StopsOnFailureAndSkipsOversizedCurrentInput()
    {
        foreach (var oversized in new[] { false, true })
        {
            var store = new InMemorySessionStore();
            var provider = new Probe("");
            var runtime = Runtime(store, provider);
            var original = await Seed(runtime, store);
            original = await store.CommitAsync(original with { Messages = [new("user", new string('x', 9000)),
                new("assistant", "old"), new("user", "recent"), new("assistant", "answer")] }, original.Revision, default);
            await runtime.ConfigureContextAsync(original.Id, new(2048, 256));
            var events = new List<AgentEvent>();
            var failed = false;
            try
            {
                await foreach (var item in runtime.RunAsync(original.Id, oversized ? new string('z', 9000) : "next")) events.Add(item);
            }
            catch (InvalidOperationException) when (!oversized) { failed = true; }
            Require(failed == !oversized, "Unexpected automatic compression submission outcome.");
            var saved = (await runtime.GetAsync(original.Id))!;
            Require(saved.ContextSummary is null && JsonSerializer.Serialize(saved.Messages) == JsonSerializer.Serialize(original.Messages),
                "Failed preflight changed the transcript.");
            if (oversized)
                Require(provider.Requests.Count == 0 && saved.ContextOperations.Count == 0 && events.Any(e => e.Type == "context_limit"),
                    "An oversized current message caused futile summary calls.");
            else
                Require(saved.Runs.Count == 0 && saved.ContextOperations.Single().Status == "failed" &&
                    events.Any(e => e.Type == "context_compression_failed"), "Failed summary dispatched a run or omitted SDK outcome.");
        }
    }

    private static async Task Compression_TruncationRetriesOnceAndPreservesHistory()
    {
        foreach (var alwaysTruncated in new[] { false, true })
        {
            var store = new InMemorySessionStore();
            var provider = new TruncationProbe(alwaysTruncated);
            var runtime = Runtime(store, provider);
            var original = await Seed(runtime, store);
            var failed = false;
            try { await runtime.CompressContextAsync(original.Id); }
            catch (InvalidOperationException) { failed = true; }
            var saved = (await runtime.GetAsync(original.Id))!;
            var operation = saved.ContextOperations.Single();
            Require(failed == alwaysTruncated && provider.Requests.Count == 2, "Truncation retry was missing or unbounded.");
            Require(provider.Requests[0].MaxOutputTokens == 2048 && provider.Requests[1].MaxOutputTokens == 4000 &&
                provider.Requests[0].Messages.Single().Text == provider.Requests[1].Messages.Single().Text,
                "Retry failed to increase output or reused a truncated summary.");
            Require(operation.Calls.Count == 2 && operation.Calls.All(c => c.Usage?.Output is not null && c.ContextBudget?.Exceeded == false) &&
                operation.Calls[0].Status == "truncated", "Retry billing or final budget validation missing.");
            Require(JsonSerializer.Serialize(saved.Messages) == JsonSerializer.Serialize(original.Messages), "Retry changed durable history.");
            Require(alwaysTruncated
                ? saved.ContextSummary is null && operation.ErrorCode == "summary_output_truncated" && operation.Status == "failed"
                : saved.ContextSummary?.Text == "goals and constraints" && operation.Status == "completed" && operation.Calls[1].Status == "completed",
                "Truncated summary committed or successful retry was rejected.");
        }
    }

    private sealed class TruncationProbe(bool alwaysTruncated) : IModelProvider
    {
        public ModelContextLimits ContextLimits => new(8000, 2000) { MaxOutputTokens = 64000, SafetyMarginTokens = 400 };
        public List<ModelRequest> Requests { get; } = [];
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct)
        {
            Requests.Add(request);
            var truncated = alwaysTruncated || Requests.Count == 1;
            return Task.FromResult(new AgentMessage("assistant", truncated ? "unfinished material" : "goals and constraints")
                { ModelResponse = new(new(100, truncated ? request.MaxOutputTokens : 20), "fake", "summary", truncated ? "length" : "stop") });
        }
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task Drain<T>(IAsyncEnumerable<T> stream) { await foreach (var _ in stream) { } }
    private sealed class Probe(string reply) : IModelProvider
    {
        public List<ModelRequest> Requests { get; } = [];
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct)
        { Requests.Add(request); return Task.FromResult(new AgentMessage("assistant", reply) { ModelResponse = new(new(100, 20), "fake", "summary-response") }); }
    }
    private sealed class BlockingProbe : IModelProvider
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct)
        { Entered.TrySetResult(); await Release.Task.WaitAsync(ct); return new("assistant", "short summary"); }
    }
}

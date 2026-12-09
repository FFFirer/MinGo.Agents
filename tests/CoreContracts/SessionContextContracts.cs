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
        Console.WriteLine("Session context: persisted summary, preserved transcript, next-request replay, atomic failure and concurrent exclusion");
    }

    private static AgentRuntime Runtime(ISessionStore store, IModelProvider provider) => new(store,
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
            Require(saved.Revision == original.Revision && saved.ContextSummary is null && JsonSerializer.Serialize(saved.Messages) == JsonSerializer.Serialize(original.Messages),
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

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task Drain<T>(IAsyncEnumerable<T> stream) { await foreach (var _ in stream) { } }
    private sealed class Probe(string reply) : IModelProvider
    {
        public List<ModelRequest> Requests { get; } = [];
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct)
        { Requests.Add(request); return Task.FromResult(new AgentMessage("assistant", reply)); }
    }
    private sealed class BlockingProbe : IModelProvider
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct)
        { Entered.TrySetResult(); await Release.Task.WaitAsync(ct); return new("assistant", "short summary"); }
    }
}

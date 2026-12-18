using System.Diagnostics;
using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;
using MinGo.Agents.Hosting;

internal static class ModelCallLedgerContracts
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static async Task Drain(IAsyncEnumerable<AgentEvent> events) { await foreach (var _ in events) { } }
    private static async Task Reject(Func<Task> action)
    { try { await action(); } catch (Exception e) when (e is IOException or AgentExecutionException or OperationCanceledException) { return; } throw new Exception("Expected a visible persistence/cancellation failure."); }
    private static AgentRuntime Runtime(ISessionStore sessions, IModelCallStore ledger, Probe model, bool stages = false,
        Action<string>? diagnostic = null) => new HarnessBuilder()
        .AddModels([new("probe", model)], [new("probe", "probe", "probe")])
        .AddPreset(new("ledger", "Ledger", "", [], 0) { Stages = stages
            ? [new("first", "First", "", [], 0), new("second", "Second", "", [], 0)] : [] })
        .Build(sessions, new() { ModelCalls = ledger, Price = call => call.Usage?.Output is null ? null : new(.25m, "CNY", "price-v1"), PolicyDiagnostic = diagnostic });

    public static async Task VerifyAsync()
    {
        var root = Directory.CreateTempSubdirectory("mingo-ledger-").FullName;
        try
        {
            foreach (var backend in new[] { "memory", "json", "sqlite" })
            {
                var folder = Path.Combine(root, backend); Directory.CreateDirectory(folder);
                var memorySessions = new InMemorySessionStore(); var memoryLedger = new InMemoryModelCallStore();
                var fileSessions = new SemaphoreSlim(1); var fileLedger = new SemaphoreSlim(1);
                ISessionStore Sessions() => backend == "memory" ? memorySessions : backend == "json"
                    ? new FileSessionStore(Path.Combine(folder, "sessions"), fileSessions) : new SqliteSessionStore(Path.Combine(folder, "sessions.db"));
                IModelCallStore Ledger() => backend == "memory" ? memoryLedger : OpenLedger(backend, folder, fileLedger);
                await HistoryFailure(Sessions, Ledger);
                await StagesCompressionCancellation(Sessions, Ledger);
                await WriteFailure(Sessions, Ledger);
                await MigrationAndRevisions(Sessions, Ledger);
                Console.WriteLine($"Model ledger ({backend}): independent history failure, stages, summary attempts, cancellation, write failures, migration, deduplication and retained deletion passed.");
            }
            foreach (var backend in new[] { "json", "sqlite" }) await ProcessCrash(backend, Path.Combine(root, "crash-" + backend));
        }
        finally { Directory.Delete(root, true); }
    }
    private static IModelCallStore OpenLedger(string backend, string folder, SemaphoreSlim? gate = null) => backend == "json"
        ? new FileModelCallStore(Path.Combine(folder, "ledger"), gate) : new SqliteModelCallStore(Path.Combine(folder, "sessions.db"));

    private static async Task HistoryFailure(Func<ISessionStore> sessions, Func<IModelCallStore> ledger)
    {
        var failure = new FailingSessions(sessions()); var model = new Probe();
        var runtime = Runtime(failure, ledger(), model);
        var session = await runtime.CreateAsync("probe", null, "ledger");
        failure.Fail = true;
        await Reject(() => Drain(runtime.RunAsync(session.Id, "must retain usage even without history")));
        runtime = Runtime(sessions(), ledger(), new());
        var rows = await runtime.ReadModelCallsAsync(session.Id);
        Check(rows.Length == 1 && rows[0].Call is { Usage.Input: 17, Usage.Output: 5, Cost.PriceVersion: "price-v1" }, "History failure lost ledger usage/cost.");
        Check(!JsonSerializer.Serialize(rows).Contains("must retain usage even without history"), "Ledger retained prompt previews.");
        var report = await Report(sessions(), runtime, session.Id);
        Check(report.GetProperty("callCount").GetInt32() == 1 && report.GetProperty("summary").GetProperty("input").GetInt32() == 17,
            "Usage did not include a call missing from committed history.");
        var summaryFailure = new FailingSessions(sessions());
        runtime = Runtime(summaryFailure, ledger(), new());
        session = await Seed(runtime, summaryFailure);
        summaryFailure.Fail = true;
        await Reject(() => runtime.CompressContextAsync(session.Id));
        rows = await Runtime(sessions(), ledger(), new()).ReadModelCallsAsync(session.Id);
        Check(rows.Length > 0 && rows.All(row => row.ContextOperationId is not null && row.Call.Purpose == "compaction" && row.Call.Usage?.Output == 5),
            "A failed summary history commit erased its independent calls.");
    }
    private static async Task StagesCompressionCancellation(Func<ISessionStore> sessions, Func<IModelCallStore> ledger)
    {
        var store = sessions(); var model = new Probe(); var runtime = Runtime(store, ledger(), model, stages: true);
        var session = await runtime.CreateAsync("probe", null, "ledger");
        await Drain(runtime.RunAsync(session.Id, "staged work"));
        var rows = await runtime.ReadModelCallsAsync(session.Id);
        Check(rows.Length == 2 && rows.Select(row => row.Call.StageId).Order().SequenceEqual(new[] { "first", "second" }) &&
            rows.All(row => row.RunId == rows[0].RunId && row.Call.LogicalCallId == row.Call.Id && row.Call.Attempt == 1), "Stage identities were lost.");
        var queries = new SessionQueries(store, runtime);
        var run = await queries.GetRunAsync(session.Id, rows[0].RunId!.Value);
        Check(run!.ModelCalls.Count == 2 && run.ModelCalls.All(call => call.Cost?.Currency == "CNY"), "Run detail disagrees with ledger.");

        model = new Probe { TruncateFirst = true }; runtime = Runtime(store, ledger(), model);
        session = await Seed(runtime, store);
        await runtime.CompressContextAsync(session.Id);
        rows = await runtime.ReadModelCallsAsync(session.Id);
        Check(rows.Length == 2 && rows[0].ContextOperationId == rows[1].ContextOperationId &&
            rows[0].Call.LogicalCallId == rows[1].Call.LogicalCallId && rows.Select(row => row.Call.Attempt).Order().SequenceEqual(new[] { 1, 2 }) &&
            rows.Any(row => row.Call.Status == "truncated"), "Summary retry lost logical/attempt attribution.");
        var report = await Report(store, runtime, session.Id); var sum = report.GetProperty("summary");
        Check(sum.GetProperty("requests").GetInt32() == 2 && sum.GetProperty("compactions").GetInt32() == 1 &&
            sum.GetProperty("cost").GetProperty("CNY").GetDecimal() == .5m, "Summary counts, attempts or cost duplicated.");

        foreach (var compression in new[] { false, true })
        {
            model = new Probe { Block = true }; runtime = Runtime(store, ledger(), model);
            session = compression ? await Seed(runtime, store) : await runtime.CreateAsync("probe", null, "ledger");
            using var stop = new CancellationTokenSource();
            var pending = compression ? runtime.CompressContextAsync(session.Id, stop.Token) : Drain(runtime.RunAsync(session.Id, "cancel after observed usage", stop.Token));
            await model.Observed.Task.WaitAsync(TimeSpan.FromSeconds(10)); stop.Cancel(); await Reject(() => pending);
            rows = await Runtime(sessions(), ledger(), new()).ReadModelCallsAsync(session.Id);
            Check(rows.Length == 1 && rows[0].Call is { Status: "cancelled", Usage.Input: 17, Usage.Output: null, DurationMs: not null },
                "Cancelled inference/summary lost observed partial usage or fabricated unknown output.");
        }
        foreach (var compression in new[] { false, true })
        {
            model = new Probe { Fail = true }; runtime = Runtime(store, ledger(), model);
            session = compression ? await Seed(runtime, store) : await runtime.CreateAsync("probe", null, "ledger");
            await Reject(() => compression ? runtime.CompressContextAsync(session.Id) : Drain(runtime.RunAsync(session.Id, "upstream failure")));
            rows = await runtime.ReadModelCallsAsync(session.Id);
            Check(rows.Length == 1 && rows[0].Call is { Status: "failed", Usage.Input: 17, Usage.Output: null }, "Failed inference/summary omitted observed usage.");
        }
    }
    private static async Task WriteFailure(Func<ISessionStore> sessions, Func<IModelCallStore> ledger)
    {
        foreach (var boundary in new[] { "start", "observed", "terminal", "terminal-after-write" })
        {
            var model = new Probe(); var diagnostics = new List<string>();
            var failure = new FailingLedger(ledger(), entry => boundary == "start" || boundary == "observed" && entry.Call.Usage is not null ||
                boundary.StartsWith("terminal", StringComparison.Ordinal) && entry.Call.Status != "running",
                failAfterWrite: boundary == "terminal-after-write") { Enabled = false };
            var runtime = Runtime(sessions(), failure, model, diagnostic: diagnostics.Add);
            await runtime.InitializeModelCallsAsync();
            failure.Enabled = true;
            var session = await runtime.CreateAsync("probe", null, "ledger");
            await Reject(() => Drain(runtime.RunAsync(session.Id, "fail ledger")));
            Check(diagnostics.Contains("model_call_ledger_write") && (boundary != "start" || model.Count == 0), "Ledger failure was silent or dispatched after failed start evidence.");
            if (boundary == "terminal-after-write")
                Check((await ledger().ListAsync(session.Id)).Single().Call is { Status: "completed", Usage.Output: 5 },
                    "An uncertain ledger acknowledgement erased a committed terminal observation.");
            await ModelCallLedger.RecoverAsync(ledger());
            await Drain(Runtime(sessions(), ledger(), new()).RunAsync((await Runtime(sessions(), ledger(), new()).CreateAsync("probe", null, "ledger")).Id, "recovered store"));
        }
    }
    private static async Task MigrationAndRevisions(Func<ISessionStore> sessions, Func<IModelCallStore> ledger)
    {
        var store = sessions(); var session = await Runtime(store, ledger(), new()).CreateAsync("probe", null, "ledger");
        var start = DateTimeOffset.UtcNow.AddMinutes(-1); var runId = Guid.NewGuid();
        var call = new ModelCall(Guid.NewGuid(), 0, "old", "old", start) { Status = "completed", EndedAt = start.AddSeconds(1), Usage = new(8, null), Cost = new(.125m, "USD", "old-price") };
        session = await store.CommitAsync(session with { Runs = [new(runId, "probe", "", start, "completed", []) { ModelCalls = [call, call with { Id = Guid.Empty, Round = 1 }] }] }, session.Revision, default);
        var failing = new FailingLedger(ledger(), _ => true, failAfterWrite: true);
        await Reject(() => ModelCallLedger.ImportAsync(failing, [session]));
        await ModelCallLedger.ImportAsync(ledger(), [session]); await ModelCallLedger.ImportAsync(ledger(), [session]);
        var entries = await ledger().ListAsync(session.Id);
        Check(entries.Length == 2 && entries.All(row => row.Call.Usage?.Output is null), "Restarted migration duplicated calls or zero-filled unknown usage.");
        var entry = entries.Single(row => row.Call.Id == call.Id);
        await ledger().UpsertAsync(entry with { Revision = 3, Call = call with { Usage = new(9, 4) } });
        await ledger().UpsertAsync(entry with { Revision = 2, Call = call with { Usage = new(0, 0) } });
        await ledger().UpsertAsync(entry with { Revision = 3, Call = call with { Usage = new(1, 1) } });
        await Task.WhenAll(Enumerable.Range(4, 4).Reverse().Select(revision => ledger().UpsertAsync(
            entry with { Revision = revision, Call = call with { Usage = new(9, 4) } })));
        Check((await ledger().ListAsync(session.Id)).Single(row => row.Call.Id == call.Id).Revision == 7,
            "Concurrent writers lost the greatest call revision.");
        var runtime = Runtime(store, ledger(), new()); var report = await Report(store, runtime, session.Id);
        Check(report.GetProperty("callCount").GetInt32() == 2 && report.GetProperty("summary").GetProperty("input").GetInt32() == 17,
            "Out-of-order revisions or snapshot coexistence overcounted/overwrote ledger.");
        Check(report.GetProperty("summary").GetProperty("cost").GetProperty("USD").GetDecimal() == .25m &&
            (await runtime.ReadModelCallsAsync(session.Id)).All(row => row.Call.Cost?.PriceVersion == "old-price"),
            "Legacy currency, valuation or price version was recomputed.");
        await runtime.DeleteAsync(session.Id);
        report = await Report(store, runtime, session.Id);
        Check(report.GetProperty("callCount").GetInt32() == 2 && (await ledger().ListAsync(session.Id)).Length == 2,
            "Session deletion removed retained usage or broke usage grouping.");
    }
    private static async Task<AgentSession> Seed(AgentRuntime runtime, ISessionStore store)
    {
        var session = await runtime.CreateAsync("probe", null, "ledger");
        return await store.CommitAsync(session with { Messages = [new("user", new string('x', 1800)), new("assistant", "old"), new("user", "recent"), new("assistant", "recent")] }, session.Revision, default);
    }
    private static async Task<JsonElement> Report(ISessionStore store, AgentRuntime runtime, Guid sessionId) => JsonSerializer.SerializeToElement(
        await new UsageQueries(new(store, runtime)).QueryAsync(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), null, null, sessionId, TimeZoneInfo.Utc, null, 0, default));

    private static async Task ProcessCrash(string backend, string root)
    {
        Directory.CreateDirectory(root);
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        foreach (var arg in new[] { typeof(ModelCallLedgerContracts).Assembly.Location, "ledger-child", backend, root }) start.ArgumentList.Add(arg);
        using var child = Process.Start(start)!;
        try
        {
            Check(await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)) == "usage-observed", "Ledger child did not reach durable usage boundary.");
            child.Kill(true); await child.WaitForExitAsync();
            var ledger = OpenLedger(backend, root); var before = (await ledger.ListAsync()).Single();
            Check(before.Call.Status == "running" && before.Call.Usage?.Input == 17, "Crash lost observed usage.");
            await ModelCallLedger.RecoverAsync(ledger); var after = (await OpenLedger(backend, root).ListAsync()).Single();
            Check(after.Call is { Status: "interrupted", Usage.Output: null } && after.Call.EndedAt == before.ObservedAt &&
                after.Call.DurationMs == before.Call.DurationMs, "Recovery fabricated output or counted downtime as execution.");
            await ModelCallLedger.RecoverAsync(ledger);
            Check((await ledger.ListAsync()).Single().Revision == after.Revision, "Repeated recovery rewrote terminal evidence.");
            Console.WriteLine($"Model ledger process ({backend}): killed after partial usage; restart retained evidence and bounded duration, unknown tokens remained null.");
        }
        finally { if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(); } }
    }
    public static async Task RunChildAsync(string backend, string root)
    {
        ISessionStore store = backend == "json" ? new FileSessionStore(Path.Combine(root, "sessions")) : new SqliteSessionStore(Path.Combine(root, "sessions.db"));
        var model = new Probe { Block = true }; var runtime = Runtime(store, OpenLedger(backend, root), model);
        var session = await runtime.CreateAsync("probe", null, "ledger");
        var pending = Drain(runtime.RunAsync(session.Id, "crash after usage"));
        await model.Observed.Task; Console.WriteLine("usage-observed"); Console.Out.Flush(); await pending;
    }
    private sealed class Probe : IModelProvider
    {
        public ModelContextLimits ContextLimits => new(32768, 1024) { MaxOutputTokens = 8192 };
        public bool Block, TruncateFirst, Fail; public int Count;
        public TaskCompletionSource Observed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct)
        {
            Count++;
            if (request.ObserveResponse is { } observe) await observe(new(new(17, null), "actual-model", "upstream"), ct);
            Observed.TrySetResult();
            if (Fail) throw new IOException("Upstream failed after partial usage.");
            if (Block) await Task.Delay(Timeout.Infinite, ct);
            return new("assistant", "short summary") { ModelResponse = new(new(17, 5), "actual-model", "upstream", TruncateFirst && Count == 1 ? "length" : "stop") };
        }
    }
    private sealed class FailingSessions(ISessionStore inner) : ISessionStore
    {
        public bool Fail;
        public Task<AgentSession[]> ListAsync(CancellationToken ct) => inner.ListAsync(ct);
        public Task<AgentSession?> GetAsync(Guid id, CancellationToken ct) => inner.GetAsync(id, ct);
        public Task<bool> DeleteAsync(Guid id, CancellationToken ct) => inner.DeleteAsync(id, ct);
        public Task<AgentSession> CommitAsync(AgentSession session, long? revision, CancellationToken ct)
        {
            if (Fail && (session.ContextOperations.Count > 0 || session.Runs.Any(run => run.ModelCalls.Any(call => call.Usage is not null))))
                throw new IOException("History commit unavailable.");
            return inner.CommitAsync(session, revision, ct);
        }
    }
    private sealed class FailingLedger(IModelCallStore inner, Func<ModelCallEntry, bool> fail, bool failAfterWrite = false) : IModelCallStore
    {
        public bool Enabled = true;
        public Task<ModelCallEntry[]> ListAsync(Guid? sessionId = null, CancellationToken ct = default) => inner.ListAsync(sessionId, ct);
        public async Task UpsertAsync(ModelCallEntry entry, CancellationToken ct = default)
        {
            if (!Enabled || !fail(entry)) { await inner.UpsertAsync(entry, ct); return; }
            if (failAfterWrite) await inner.UpsertAsync(entry, ct);
            throw new IOException("Ledger unavailable.");
        }
    }
}

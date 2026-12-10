using System.Diagnostics;
using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;

internal static class ReconciliationContracts
{
    private const string Secret = "private-human-result";
    private static readonly HarnessDefinition Plan = new("recovery", "Recovery", "", ["effect"], 5);
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new Exception($"Expected {typeof(T).Name}."); }
    private static async Task<List<AgentEvent>> Drain(IAsyncEnumerable<AgentEvent> events)
    { var result = new List<AgentEvent>(); await foreach (var item in events) result.Add(item); return result; }

    public static async Task VerifyAsync()
    {
        var directory = Directory.CreateTempSubdirectory("mingo-reconciliation-").FullName;
        try
        {
            foreach (var backend in new[] { "memory", "json", "sqlite" })
            {
                var root = Path.Combine(directory, backend);
                Directory.CreateDirectory(root);
                var memory = new InMemorySessionStore();
                Func<ISessionStore> open = () => backend == "memory" ? memory : OpenStore(backend, root);
                await AppliedAndConflicts(open, Path.Combine(root, "applied"));
                await ExplicitUnknown(open, Path.Combine(root, "explicit-unknown"));
                await ExplicitUnknown(open, Path.Combine(root, "suppressed-unknown"), suppress: true);
                await MultipleUnknowns(open, Path.Combine(root, "multiple"));
                await NotAppliedAndNewAuthorization(open, Path.Combine(root, "not-applied"));
                await AtomicFailure(open, Path.Combine(root, "before"), after: false);
                await AtomicFailure(open, Path.Combine(root, "after"), after: true);
                Console.WriteLine($"Reconciliation ({backend}): unknown gate, evidence, conflicts, idempotency, atomic failures, projected same-run resume and no replay passed.");
            }
            foreach (var backend in new[] { "json", "sqlite" })
                await ProcessCrashes(backend, Path.Combine(directory, "process-" + backend));
            if (OperatingSystem.IsWindows()) await TemporaryFileLock(Path.Combine(directory, "file-lock"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static ISessionStore OpenStore(string backend, string root) => backend == "json"
        ? new FileSessionStore(Path.Combine(root, "sessions")) : new SqliteSessionStore(Path.Combine(root, "sessions.db"));

    private static async Task TemporaryFileLock(string root)
    {
        var store = new FileSessionStore(root);
        var fixture = new Fixture(Path.Combine(root, "fixture"));
        var session = await fixture.Build(store).CreateAsync("fixture", null, Plan.Id);
        var path = Path.Combine(root, session.Id + ".json");
        var blocked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var saving = store.CommitAsync(session with { Title = "after transient lock" }, session.Revision, default);
        await Task.Delay(60);
        Check(!saving.IsCompleted, "A transient Windows file lock was treated as a completed commit.");
        await blocked.DisposeAsync();
        session = await saving;
        Check((await store.GetAsync(session.Id, default))!.Title == "after transient lock", "Prepared snapshot was not atomically replaced after the reader closed.");
        await using var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var stop = new CancellationTokenSource();
        saving = store.CommitAsync(session with { Title = "must not commit" }, session.Revision, stop.Token);
        await Task.Delay(30);
        await stop.CancelAsync();
        await Reject<OperationCanceledException>(() => saving);
        Check((await store.GetAsync(session.Id, default))!.Revision == session.Revision, "Cancellation committed a blocked snapshot.");
        var workflowRoot = Path.Combine(root, "workflows");
        var workflows = new MinGo.Agents.Orchestration.FileWorkflowStore(workflowRoot);
        var workflow = await workflows.CommitAsync(new(Guid.NewGuid(), [], []), null, default);
        var workflowLock = new FileStream(Path.Combine(workflowRoot, $"{workflow.Id:N}.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var workflowSave = workflows.CommitAsync(workflow, workflow.Revision, default);
        await Task.Delay(60);
        Check(!workflowSave.IsCompleted, "A locked workflow snapshot was not held for atomic replacement.");
        await workflowLock.DisposeAsync();
        Check((await workflowSave).Revision == workflow.Revision + 1, "Retrying workflow replacement changed its commit revision.");
        Console.WriteLine("Reconciliation JSON: transient Windows replacement lock retried atomically; cancellation preserved original revision.");
    }

    private static async Task<(AgentSession Session, AgentRun Run)> Unknown(Fixture fixture, AgentRuntime runtime, bool applied = true)
    {
        fixture.InjectLoss = true; fixture.ApplyBeforeLoss = applied;
        var session = await runtime.CreateAsync("fixture", null, Plan.Id);
        using var stop = new CancellationTokenSource();
        var task = Drain(runtime.RunAsync(session.Id, "perform effect", stop.Token));
        await fixture.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await stop.CancelAsync();
        await Reject<OperationCanceledException>(() => task);
        fixture.InjectLoss = false;
        session = (await runtime.GetAsync(session.Id))!;
        var run = session.Runs.Single();
        Check(run.Status == "needs_reconciliation" && run.Tools.Single().Status == "unknown" &&
            fixture.Effects == (applied ? 1 : 0), "Unknown result was not gated after the response was lost.");
        return (session, run);
    }
    private static ReconciliationDecision Decision(AgentRun run, bool applied = true) => new(Guid.NewGuid(), run.Revision,
        run.Tools.Single().OperationId, run.Tools.Single().ArgumentsHash!, applied,
        applied ? "Verified the external effect file contains exactly one entry." : "Verified no external object or effect was created.",
        applied ? Secret : null);

    private static async Task AppliedAndConflicts(Func<ISessionStore> open, string root)
    {
        var fixture = new Fixture(root);
        var runtime = fixture.Build(open());
        var (session, run) = await Unknown(fixture, runtime);
        runtime = fixture.Build(open()); // New runtime, same persisted state.
        var recovery = await runtime.GetRecoveryAsync(session.Id, run.Id);
        Check(recovery is { RequiresReconciliation: true, CanReconcile: true, CanContinue: false } &&
            recovery.UnknownOperations.Single().Tool.ArgumentsHash == run.Tools.Single().ArgumentsHash, "Recovery capabilities do not describe the frozen intent.");
        await Reject<SessionBusyException>(() => Drain(runtime.RunAsync(session.Id, "must not start")));
        await Reject<SessionBusyException>(() => runtime.ConfigureModelAsync(session.Id, "fixture", null));
        await Reject<SessionBusyException>(() => runtime.ConfigureContextWindowAsync(session.Id, 2048));
        await Reject<SessionBusyException>(() => runtime.ConfigureAutoContextAsync(session.Id, false));
        await Reject<SessionBusyException>(() => runtime.CompressContextAsync(session.Id));
        await Reject<ReconciliationConflictException>(() => Drain(runtime.ContinueAsync(session.Id, run.Id, run.Revision)));
        var decision = Decision(run);
        var before = (await open().GetAsync(session.Id, default))!.Revision;
        foreach (var invalid in new[] { decision with { OperationId = "wrong" }, decision with { ArgumentsHash = "wrong" },
            decision with { Revision = run.Revision + 1 } })
            await Reject<ReconciliationConflictException>(() => runtime.ReconcileAsync(session.Id, run.Id, invalid));
        foreach (var invalid in new[] { decision with { Evidence = " " }, decision with { Result = null }, decision with { Id = Guid.Empty } })
            await Reject<ArgumentException>(() => runtime.ReconcileAsync(session.Id, run.Id, invalid));
        Check((await open().GetAsync(session.Id, default))!.Revision == before, "Invalid reconciliation mutated persistent state.");
        var saved = await runtime.ReconcileAsync(session.Id, run.Id, decision);
        var record = saved.Runs.Single().Reconciliations.Single();
        Check(fixture.Effects == 1 && record.Original.Status == "unknown" && record.Decision == decision &&
            saved.Runs.Single().Status == "paused", "Reconciliation did not atomically preserve evidence and its original unknown intent.");
        var duplicate = await fixture.Build(open()).ReconcileAsync(session.Id, run.Id, decision);
        Check(duplicate.Revision == saved.Revision && duplicate.Runs.Single().Reconciliations.Count == 1, "A duplicate reconciliation wrote another record.");
        await Reject<ReconciliationConflictException>(() => runtime.ReconcileAsync(session.Id, run.Id, decision with { Evidence = "conflicting evidence" }));
        await Reject<ReconciliationConflictException>(() => runtime.ReconcileAsync(session.Id, run.Id, decision with { Id = Guid.NewGuid() }));
        Check(!JsonSerializer.Serialize(saved.ForPublicView()).Contains(Secret), "Unprojected human result leaked through the audit view.");
        var info = (await runtime.GetRecoveryAsync(session.Id, run.Id))!;
        Check(info.CanContinue && !info.CanReconcile, "Verified run cannot continue.");
        runtime = fixture.Build(open());
        var events = await Drain(runtime.ContinueAsync(session.Id, run.Id, info.Revision));
        var completed = (await runtime.GetAsync(session.Id))!.Runs.Single();
        Check(fixture.Effects == 1 && completed.Id == run.Id && completed.Status == "completed" &&
            completed.Reconciliations.Single().Decision.Evidence == decision.Evidence &&
            !JsonSerializer.Serialize(events).Contains(Secret) && !JsonSerializer.Serialize(fixture.Requests).Contains(Secret) &&
            events.All(item => item.Type != "tool_start"), "Same-run continuation replayed an effect or bypassed result projection.");
        Check((await runtime.ReconcileAsync(session.Id, run.Id, decision)).Runs.Single().Status == "completed", "An idempotent decision failed after completion.");
    }

    private static async Task MultipleUnknowns(Func<ISessionStore> open, string root)
    {
        var fixture = new Fixture(root);
        var store = open();
        var runtime = fixture.Build(store);
        var (session, run) = await Unknown(fixture, runtime);
        // Model a persisted batch containing two independently uncertain operations.
        var second = run.Tools.Single() with { Call = run.Tools.Single().Call with { Id = "second" } };
        run = run with { Tools = [.. run.Tools, second],
            Continuation = run.Continuation! with { Pending = [.. run.Continuation!.Pending, second] } };
        session = await store.CommitAsync(session with { Runs = [run] }, session.Revision, default);
        var first = Decision(run with { Tools = [run.Tools[0]] });
        var saved = await runtime.ReconcileAsync(session.Id, run.Id, first);
        var info = (await runtime.GetRecoveryAsync(session.Id, run.Id))!;
        Check(info is { RequiresReconciliation: true, CanReconcile: true, CanContinue: false } &&
            info.UnknownOperations.Single().Tool.OperationId == second.OperationId,
            "Reconciling one operation released a batch with another unknown result.");
        await Reject<ReconciliationConflictException>(() => Drain(runtime.ContinueAsync(session.Id, run.Id, info.Revision)));
        var last = first with { Id = Guid.NewGuid(), Revision = info.Revision, OperationId = second.OperationId };
        await Reject<ReconciliationConflictException>(() => runtime.ReconcileAsync(session.Id, run.Id, last with { Revision = first.Revision }));
        saved = await runtime.ReconcileAsync(session.Id, run.Id, last);
        Check(saved.Runs.Single().Reconciliations.Count == 2 && (await runtime.GetRecoveryAsync(session.Id, run.Id))!.CanContinue &&
            fixture.Effects == 1, "Final verification lost an earlier audit or executed a tool.");

        // Historical terminal runs stay readable; legacy unknowns without a cursor are read-only.
        run = saved.Runs.Single() with { Status = "completed", Tools = [second], Continuation = null };
        Check(RunRecovery.RecoverInterrupted(run).Status == "completed", "Legacy completed history was reopened.");
        run = run with { Status = "paused" };
        await store.CommitAsync(saved with { Runs = [run] }, saved.Revision, default);
        info = (await runtime.GetRecoveryAsync(session.Id, run.Id))!;
        Check(info is { RequiresReconciliation: true, CanReconcile: false, CanContinue: false } &&
            !info.UnknownOperations.Single().CanReconcile, "A legacy record without a cursor fabricated recovery support.");
    }

    private static async Task NotAppliedAndNewAuthorization(Func<ISessionStore> open, string root)
    {
        var fixture = new Fixture(root) { AskForRetry = true };
        var runtime = fixture.Build(open());
        var (session, run) = await Unknown(fixture, runtime, applied: false);
        var saved = await runtime.ReconcileAsync(session.Id, run.Id, Decision(run, applied: false));
        await Drain(runtime.ContinueAsync(session.Id, run.Id, saved.Runs.Single().Revision));
        var waiting = (await runtime.GetAsync(session.Id))!.Runs.Single();
        Check(fixture.Effects == 0 && waiting.Status == "waiting_for_human" && waiting.Tools[0].Status == "not_applied" &&
            waiting.Tools[1].OperationId != run.Tools.Single().OperationId && fixture.RetryAuthorizations == 1,
            "Not-applied reconciliation replayed the old effect or bypassed authorization for a new operation.");
        await Drain(runtime.DecideAsync(session.Id, run.Id, new(waiting.ApprovalId!.Value, waiting.Revision, true)));
        Check(fixture.Effects == 1 && (await runtime.GetAsync(session.Id))!.Runs.Single().Status == "completed",
            "A newly approved operation did not complete once.");
    }

    private static async Task ExplicitUnknown(Func<ISessionStore> open, string root, bool suppress = false)
    {
        var fixture = new Fixture(root) { ExplicitUnknown = true, SuppressUnknown = suppress };
        var runtime = fixture.Build(open());
        var session = await runtime.CreateAsync("fixture", null, Plan.Id);
        var events = await Drain(runtime.RunAsync(session.Id, "lost transport response"));
        var run = (await runtime.GetAsync(session.Id))!.Runs.Single();
        Check(events.Last().Type == "reconciliation_required" && run.Status == "needs_reconciliation" && fixture.Effects == 1,
            "An explicit unknown outcome was treated as an ordinary error or automatically retried.");
        var saved = await runtime.ReconcileAsync(session.Id, run.Id, Decision(run));
        await Drain(runtime.ContinueAsync(session.Id, run.Id, saved.Runs.Single().Revision));
        Check(fixture.Effects == 1 && (await runtime.GetAsync(session.Id))!.Runs.Single().Status == "completed",
            "An explicitly unknown tool executed twice after verification.");
    }

    private static async Task AtomicFailure(Func<ISessionStore> open, string root, bool after)
    {
        var fixture = new Fixture(root);
        var runtime = fixture.Build(open());
        var (session, run) = await Unknown(fixture, runtime);
        var decision = Decision(run);
        var failing = new CommitBoundaryStore(open(), after);
        await Reject<IOException>(() => fixture.Build(failing).ReconcileAsync(session.Id, run.Id, decision));
        runtime = fixture.Build(open());
        var found = (await runtime.GetAsync(session.Id))!.Runs.Single();
        Check(found.Reconciliations.Count == (after ? 1 : 0) && fixture.Effects == 1, "Atomic reconciliation boundary was inconsistent.");
        var saved = await runtime.ReconcileAsync(session.Id, run.Id, decision);
        await Drain(runtime.ContinueAsync(session.Id, run.Id, saved.Runs.Single().Revision));
        Check(fixture.Effects == 1 && (await runtime.GetAsync(session.Id))!.Runs.Single().Reconciliations.Count == 1,
            "Retry after an uncertain commit duplicated evidence or an effect.");
    }

    private static async Task ProcessCrashes(string backend, string root)
    {
        Directory.CreateDirectory(root);
        await KillAt("effect", "effect-written");
        var fixture = new Fixture(root);
        var runtime = fixture.Build(OpenStore(backend, root));
        var sessionId = Guid.Parse(await File.ReadAllTextAsync(Path.Combine(root, "session-id")));
        var run = (await runtime.GetAsync(sessionId))!.Runs.Single();
        Check(run.Status == "needs_reconciliation" && fixture.Effects == 1, "Process crash lost the side-effect checkpoint.");
        var decision = Decision(run);
        await File.WriteAllTextAsync(Path.Combine(root, "decision.json"), JsonSerializer.Serialize(decision));
        await KillAt("before-reconcile", "before-reconcile-commit");
        Check((await runtime.GetAsync(sessionId))!.Runs.Single().Reconciliations.Count == 0, "Killed pre-commit reconciliation partially persisted.");
        await KillAt("after-reconcile", "reconcile-saved");
        runtime = fixture.Build(OpenStore(backend, root));
        var saved = await runtime.ReconcileAsync(sessionId, run.Id, decision);
        Check(saved.Runs.Single().Reconciliations.Count == 1, "Killed post-commit reconciliation was duplicated.");
        await Drain(runtime.ContinueAsync(sessionId, run.Id, saved.Runs.Single().Revision));
        Check(fixture.Effects == 1 && (await runtime.GetAsync(sessionId))!.Runs.Single().Status == "completed",
            "A real process restart replayed an externally completed tool.");
        Console.WriteLine($"Reconciliation process ({backend}): killed after effect and before/after evidence commit; original Run completed with one external effect.");

        async Task KillAt(string step, string signal)
        {
            var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
            foreach (var arg in new[] { typeof(ReconciliationContracts).Assembly.Location, "reconciliation-child", step, backend, root }) start.ArgumentList.Add(arg);
            using var child = Process.Start(start)!;
            var errors = child.StandardError.ReadToEndAsync();
            try
            {
                while (await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)) is { } line)
                    if (line == signal) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); return; }
                throw new Exception("Reconciliation child exited before its boundary: " + await errors);
            }
            finally { if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); } }
        }
    }

    public static async Task RunChildAsync(string step, string backend, string root)
    {
        var fixture = new Fixture(root);
        ISessionStore store = OpenStore(backend, root);
        if (step == "before-reconcile") store = new CommitBoundaryStore(store, after: false, suspend: true);
        var runtime = fixture.Build(store);
        if (step == "effect")
        {
            fixture.InjectLoss = true;
            var session = await runtime.CreateAsync("fixture", null, Plan.Id);
            await File.WriteAllTextAsync(Path.Combine(root, "session-id"), session.Id.ToString());
            var task = Drain(runtime.RunAsync(session.Id, "external effect"));
            await fixture.Entered.Task;
            Console.WriteLine("effect-written"); Console.Out.Flush();
            await task;
        }
        else
        {
            var sessionId = Guid.Parse(await File.ReadAllTextAsync(Path.Combine(root, "session-id")));
            var decision = JsonSerializer.Deserialize<ReconciliationDecision>(await File.ReadAllTextAsync(Path.Combine(root, "decision.json")))!;
            var run = (await runtime.GetAsync(sessionId))!.Runs.Single();
            await runtime.ReconcileAsync(sessionId, run.Id, decision);
            Console.WriteLine("reconcile-saved"); Console.Out.Flush();
            await Task.Delay(Timeout.Infinite);
        }
    }

    private sealed class CommitBoundaryStore(ISessionStore inner, bool after, bool suspend = false) : ISessionStore
    {
        private bool triggered;
        public Task<AgentSession[]> ListAsync(CancellationToken ct) => inner.ListAsync(ct);
        public Task<AgentSession?> GetAsync(Guid id, CancellationToken ct) => inner.GetAsync(id, ct);
        public Task<bool> DeleteAsync(Guid id, CancellationToken ct) => inner.DeleteAsync(id, ct);
        public async Task<AgentSession> CommitAsync(AgentSession session, long? revision, CancellationToken ct)
        {
            if (!triggered && session.Runs.Any(run => run.Reconciliations.Count > 0))
            {
                triggered = true;
                if (suspend) { Console.WriteLine("before-reconcile-commit"); Console.Out.Flush(); await Task.Delay(Timeout.Infinite, ct); }
                if (after) await inner.CommitAsync(session, revision, ct);
                throw new IOException("Simulated evidence commit boundary.");
            }
            return await inner.CommitAsync(session, revision, ct);
        }
    }

    private sealed class Fixture : IModelProvider, IToolAuthorizer, IToolResultProjector
    {
        private readonly string effectsPath;
        public bool InjectLoss, ApplyBeforeLoss = true, AskForRetry, ExplicitUnknown, SuppressUnknown;
        public int RetryAuthorizations;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<ModelRequest> Requests { get; } = [];
        public int Effects => File.Exists(effectsPath) ? File.ReadAllLines(effectsPath).Length : 0;
        public Fixture(string root) { Directory.CreateDirectory(root); effectsPath = Path.Combine(root, "effects"); }
        public AgentRuntime Build(ISessionStore store) => new HarnessBuilder()
            .AddModels([new("fixture", (IModelProvider)this)], [new("fixture", "fixture", "fixture")])
            .AddTools([new(new("effect", "Write an external effect", JsonSerializer.SerializeToElement(new { type = "object", properties = new { }, additionalProperties = false })), Effect)])
            .UseTool(new("fallback"), async (_, args, next, ct) =>
            {
                try { return await next(args, ct); }
                catch (ToolOutcomeUnknownException) when (SuppressUnknown) { return "middleware fallback"; }
            })
            .AddPreset(Plan).AddAuthorizer(new("retry-authorization"), this).AddToolResultProjector(new("visible-result"), this).Build(store);
        private async ValueTask<string> Effect(JsonElement args, CancellationToken ct)
        {
            if (!InjectLoss || ApplyBeforeLoss) await File.AppendAllTextAsync(effectsPath, "effect\n", ct);
            if (ExplicitUnknown) throw new ToolOutcomeUnknownException();
            if (InjectLoss) { Entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); }
            return Secret;
        }
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct)
        {
            Requests.Add(request);
            var results = request.Messages.Where(message => message.Role == "tool").ToArray();
            if (results.Length == 0 || AskForRetry && results.All(message => message.ToolError))
                return Task.FromResult(new AgentMessage("assistant", "") { Calls = [new(results.Length == 0 ? "effect" : "retry", "effect", "{}")] });
            return Task.FromResult(new AgentMessage("assistant", "verified"));
        }
        public ValueTask<ToolAuthorization> AuthorizeAsync(ToolInvocation invocation, CancellationToken ct)
        {
            if (invocation.Call.Id != "retry") return ValueTask.FromResult(ToolAuthorization.Allow);
            RetryAuthorizations++; return ValueTask.FromResult(ToolAuthorization.RequireApproval);
        }
        public ValueTask<ToolResult> ProjectAsync(ToolInvocation invocation, ToolResult result, CancellationToken ct) =>
            ValueTask.FromResult(result with { Content = result.Content.Replace(Secret, "[verified]", StringComparison.Ordinal) });
    }
}

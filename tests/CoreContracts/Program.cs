using MinGo.Agents.Core;
using MinGo.Agents.Hosting;
using MinGo.Agents.Harness;

if (args is ["telemetry-probe", var telemetryEndpoint, var telemetryMode])
{
    try { await TelemetryContracts.ProbeAsync(telemetryEndpoint, telemetryMode); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args is ["sqlite-crash", var crashDatabase])
{
    _ = new SqliteSessionStore(crashDatabase);
    using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
        new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = crashDatabase }.ToString());
    connection.Open();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "DELETE FROM sessions";
    command.ExecuteNonQuery();
    Console.WriteLine("transaction-open");
    Console.Out.Flush();
    await Task.Delay(Timeout.Infinite);
    return;
}

if (args is ["reconciliation-child", var step, var backend, var root])
{
    await ReconciliationContracts.RunChildAsync(step, backend, root);
    return;
}

if (args is ["ledger-child", var ledgerBackend, var ledgerRoot])
{
    await ModelCallLedgerContracts.RunChildAsync(ledgerBackend, ledgerRoot);
    return;
}

if (args is ["--remote-only"])
{
    try { await RemoteAgentContracts.VerifyAsync(); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args is ["--tasks-only"])
{
    try { await WorkflowTaskContracts.VerifyAsync(); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args is ["--invocation-only"])
{
    var fixture = Directory.CreateTempSubdirectory("mingo-invocation-contract-").FullName;
    try { await InvocationContracts.VerifyAsync(fixture); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    finally { Directory.Delete(fixture, recursive: true); }
    return;
}

if (args is ["--ledger-only"])
{
    await ModelCallLedgerContracts.VerifyAsync();
    return;
}

if (args is ["--skills-only"])
{
    await SkillContracts.VerifyAsync();
    return;
}

if (args is ["--profiles-only"])
{
    await ProfileContracts.VerifyAsync();
    return;
}

if (args is ["--provider-expansion-only"])
{
    try
    {
        await ProviderExpansionContracts.DashScopeAsync();
        await ProviderExpansionContracts.CatalogAsync();
        await ChatClientContracts.VerifyAsync();
        await ExtensionsAIBridgeContracts.VerifyAsync();
    }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args is ["--workspace-only"])
{
    await WorkspaceContracts.VerifyAsync();
    return;
}

await ExtensionContracts.VerifyAsync();
await ProviderExpansionContracts.DashScopeAsync();
await ProviderExpansionContracts.CatalogAsync();
await ChatClientContracts.VerifyAsync();
await ExtensionsAIBridgeContracts.VerifyAsync();
await ContextContracts.VerifyAsync();
await SessionContextContracts.VerifyAsync();
await MultimodalContracts.VerifyAsync();
await RefactoringContracts.VerifyAsync();
await SessionMutationContracts.VerifyAsync();
await SemanticsContracts.VerifyAsync();
await CompositionIdentityContracts.VerifyAsync();
await RuntimeRegistrationContracts.VerifyAsync();
await SupplierContracts.VerifyAsync();
await ToolSemanticsContracts.VerifyAsync();
ServerCompositionContracts.Verify();
await CompositionContracts.VerifyAsync();
RunTransitionContracts.Verify();
await PolicyContracts.VerifyAsync();
await ReconciliationContracts.VerifyAsync();
await ModelCallLedgerContracts.VerifyAsync();
await ProfileContracts.VerifyAsync();
await WorkspaceContracts.VerifyAsync();
await SkillContracts.VerifyAsync();
await RemoteAgentContracts.VerifyAsync();
await WorkflowTaskContracts.VerifyAsync();

var tool = new ToolCall("one", "missing", "{}");
var second = new ToolCall("two", "missing", "[]");
var calls = new AgentMessage("assistant", "") { Calls = [tool, second] };
var text = new AgentMessage("assistant", "done");
await Verify(AgentLoopEndReason.Completed, [text]);
await Verify(AgentLoopEndReason.Completed, [calls, text]);
await Verify(AgentLoopEndReason.ToolRoundLimit, [calls], rounds: 0);
await Verify(AgentLoopEndReason.Failed, []);
await Verify(AgentLoopEndReason.ContextLimit, []);
using var cancelled = new CancellationTokenSource();
cancelled.Cancel();
await Verify(AgentLoopEndReason.Cancelled, [], ct: cancelled.Token);

var approvalCall = new AgentMessage("assistant", "") { Calls = [new("approved", "utc_time", "{}") { ThoughtSignature = "private-signature" }] };
var freshLoop = new AgentLoop(new ScriptedProvider([approvalCall]), new("fake", "fake", "fake"));
var checkpoint = new ToolContinuation(0, 0, [], []);
await foreach (var item in freshLoop.RunAsync(
    new(Guid.NewGuid(), [], new Dictionary<string, AgentTool> { ["utc_time"] = AgentTool.UtcTime }),
    actions: new() { RequiresApproval = _ => true }, resume: new(checkpoint, true)))
{
    if (item.Execution?.Call.ThoughtSignature is not null) throw new Exception("Event exposed model signature.");
    if (item.Type == "tool_start") throw new Exception("Stale approval executed a fresh call.");
}
if (freshLoop.Snapshot.Result?.Reason != AgentLoopEndReason.ApprovalRequired)
    throw new Exception("Fresh tool call did not suspend.");

var directory = Path.Combine(Path.GetTempPath(), "mingo-contract-" + Guid.NewGuid());
try
{
    var memory = new InMemorySessionStore();
    var fileSessions = new SemaphoreSlim(1);
    await VerifyHarnessContracts("memory", () => memory);
    await VerifyHarnessContracts("JSON", () => new FileSessionStore(directory, fileSessions));
    await VerifyHarnessContracts("SQLite", () => new SqliteSessionStore(Path.Combine(directory, "contracts.db")));
    await VerifyLegacyJson();
    await VerifySqliteImport();
    await VerifyComposition();
    await VerifyHosting();
    await InvocationContracts.VerifyAsync(directory);
    await WorkflowContracts.VerifyAsync(Path.Combine(directory, "workflow"));
}
finally
{
    if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
}

async Task VerifyHosting()
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var provider = new BlockingProvider();
    var runtime = AgentRuntime.CreateDirect(new InMemorySessionStore(), [new("fake", provider), new("other", provider)],
        [new("fake", "fake", "fake"), new("other", "other", "other")], options: new() { Admission = new(2, 1, new Dictionary<string, int>()) },
        harnesses: [new("general", "General", "", [], 2)]);
    var host = new RunHost(runtime, timeout.Token);
    var session = await host.CreateAsync("fake", "Hosting", "general");
    var other = await host.CreateAsync("fake", "Provider limit", "general");
    var independent = await host.CreateAsync("other", "Other provider", "general");
    var global = await host.CreateAsync("other", "Global limit", "general");

    var id = Guid.NewGuid();
    Require(host.Submit(session.Id, id, "first"), "First execution should be admitted.");
    var execution = host.Find(session.Id, id)!;
    await provider.Entered.Task.WaitAsync(timeout.Token);
    using (var disconnected = new CancellationTokenSource())
    {
        await using var stream = execution.ReadAsync(0, disconnected.Token).GetAsyncEnumerator();
        Require(await stream.MoveNextAsync() && stream.Current.Type == "run_start", "Initial cursor should return run_start.");
        disconnected.Cancel();
        await Reject<OperationCanceledException>(async () => { await stream.MoveNextAsync(); });
    }
    Require(execution.Status().Terminal is null && host.Submit(session.Id, id, "first") &&
        !host.Submit(session.Id, Guid.NewGuid(), "concurrent"), "Disconnect must preserve the run and session admission.");

    var otherId = Guid.NewGuid();
    Require(host.Submit(other.Id, otherId, "provider full"), "Admission failure must be queryable.");
    var providerError = (await Collect(host.Find(other.Id, otherId)!.ReadAsync(0, timeout.Token))).Last();
    Require(providerError.Code == "provider_capacity", "Provider limit should apply across sessions.");

    var independentId = Guid.NewGuid();
    Require(host.Submit(independent.Id, independentId, "second provider"), "Other provider should be admitted.");
    var independentRun = host.Find(independent.Id, independentId)!;
    await provider.SecondEntered.Task.WaitAsync(timeout.Token);
    var globalId = Guid.NewGuid();
    Require(host.Submit(global.Id, globalId, "global full"), "Global failure must be queryable.");
    var globalError = (await Collect(host.Find(global.Id, globalId)!.ReadAsync(0, timeout.Token))).Last();
    Require(globalError.Code == "global_capacity", "Global limit should apply across providers.");

    Require(host.Stop(independent.Id, independentId), "Cancellation should find the background run.");
    Require((await Collect(independentRun.ReadAsync(0, timeout.Token))).Last().Type == "stopped" &&
        independentRun.Status().Terminal?.Type == "stopped", "Cancellation must publish a queryable terminal.");
    provider.Release.TrySetResult();
    var replay = await Collect(execution.ReadAsync(1, timeout.Token));
    Require(replay.All(item => item.Type != "run_start") && replay.Last().Type == "done" &&
        (await host.GetAsync(session.Id))!.Runs.Count == 1, "Reconnection should replay only remaining events.");

    var capped = new RunHost(runtime, timeout.Token, eventCapacity: 2);
    var cappedId = Guid.NewGuid();
    Require(capped.Submit(independent.Id, cappedId, "after cancellation"), "Cancellation should release both admission slots.");
    var bounded = capped.Find(independent.Id, cappedId)!;
    while (bounded.Status().Terminal is null) await Task.Delay(10, timeout.Token);
    await Reject<RunCursorException>(() => Collect(bounded.ReadAsync(0, timeout.Token)));
    var status = bounded.Status();
    Require(status.FirstOffset > 0 && status.NextOffset - status.FirstOffset == 2 && status.Terminal?.Type == "done",
        "Terminal status and retained cursor range must survive event eviction.");
    Require((await Collect(bounded.ReadAsync(status.FirstOffset, timeout.Token))).Count == 2,
        "Replay should resume at the first retained offset.");

    var approvalRuntime = CreateRuntime(new InMemorySessionStore(),
        new ScriptedProvider([approvalCall, text]), AgentTool.UtcTime);
    var approvalHost = new RunHost(approvalRuntime, timeout.Token);
    var approvalSession = await approvalHost.CreateAsync("fake", "Approval", "general");
    var before = Guid.NewGuid();
    Require(approvalHost.Submit(approvalSession.Id, before, "approval"), "Approval run should be accepted.");
    var suspended = (await Collect(approvalHost.Find(approvalSession.Id, before)!.ReadAsync(0, timeout.Token))).Last();
    var waiting = (await approvalHost.GetAsync(approvalSession.Id))!.Runs.Single();
    var after = Guid.NewGuid();
    Require(suspended.Type == "approval_required" && approvalHost.Decide(approvalSession.Id, after, waiting.Id,
        new(waiting.ApprovalId!.Value, waiting.Revision, true)), "Hosting should accept approval recovery.");
    Require((await Collect(approvalHost.Find(approvalSession.Id, after)!.ReadAsync(0, timeout.Token))).Last().Type == "done" &&
        (await approvalHost.GetAsync(approvalSession.Id))!.Runs.Single().Id == waiting.Id, "Recovery must preserve the Harness Run ID.");
    Console.WriteLine("Hosting: disconnect, replay, cursor expiry, cancellation, provider/global admission, approval recovery");
}
async Task VerifyHarnessContracts(string name, Func<ISessionStore> openStore)
{
    await AtomicCommitAndRevisionConflict(openStore);
    await ApprovalRecoveryAndIdempotency(openStore);
    await InterruptedAndUnknownRecovery(openStore);
    Console.WriteLine($"{name}: atomic commits, revision conflicts, approval and interruption recovery");
}

async Task AtomicCommitAndRevisionConflict(Func<ISessionStore> openStore)
{
    var store = openStore();
    var initial = await store.CommitAsync(NewSession(), null, default);
    var firstRun = new AgentRun(Guid.NewGuid(), "fake", "input", DateTimeOffset.UtcNow, "completed", []);
    var first = initial with { Title = "first", Messages = [text], Runs = [firstRun] };
    var second = initial with
    {
        Title = "second", Messages = [new AgentMessage("assistant", "other output")],
        Runs = [firstRun with { Id = Guid.NewGuid(), Output = "other output" }]
    };

    var attempts = await Task.WhenAll(Task.Run(() => Attempt(first)), Task.Run(() => Attempt(second)));
    Require(attempts.Count(result => result is not null) == 1, "Exactly one commit must win.");
    var winner = attempts.OfType<AgentSession>().Single();
    using var cancelledWrite = new CancellationTokenSource();
    cancelledWrite.Cancel();
    await Reject<OperationCanceledException>(async () =>
        await store.CommitAsync(initial with { Title = "cancelled" }, winner.Revision, cancelledWrite.Token));
    var persisted = (await openStore().GetAsync(initial.Id, default))!;
    Require(persisted.Revision == initial.Revision + 1 && persisted.Title == winner.Title &&
        persisted.Messages.Select(m => m.Text).SequenceEqual(winner.Messages.Select(m => m.Text)) &&
        persisted.Runs.Select(r => r.Id).SequenceEqual(winner.Runs.Select(r => r.Id)),
        "A loser or cancelled commit changed the winning snapshot.");

    async Task<AgentSession?> Attempt(AgentSession proposed)
    {
        try { return await openStore().CommitAsync(proposed, initial.Revision, default); }
        catch (SessionRevisionConflictException conflict)
        {
            Require(conflict.ExpectedRevision == initial.Revision &&
                conflict.ActualRevision == initial.Revision + 1, "Incorrect conflict revisions.");
            return null;
        }
    }
}

async Task ApprovalRecoveryAndIdempotency(Func<ISessionStore> openStore)
{
    var invocations = 0;
    var countedTool = AgentTool.UtcTime with { Execute = (_, _) =>
    {
        invocations++;
        return ValueTask.FromResult("executed");
    } };
    var runtime = CreateRuntime(openStore(), new([approvalCall]), countedTool);
    var session = await runtime.CreateAsync("fake", null, "general");
    var waiting = await Collect(runtime.RunAsync(session.Id, "test"));
    var run = (await runtime.GetAsync(session.Id))!.Runs.Single();
    Require(waiting.Last().Type == "approval_required" && run.Status == "waiting_for_human" &&
        run.ApprovalId.HasValue && invocations == 0, "Approval failed to suspend before executing.");
    var decision = new ApprovalDecision(run.ApprovalId!.Value, run.Revision, true);
    var provider = new ScriptedProvider([text]);
    runtime = CreateRuntime(openStore(), provider, countedTool);
    await Reject<ApprovalConflictException>(() =>
        Collect(runtime.DecideAsync(session.Id, run.Id, decision with { Revision = decision.Revision + 1 })));
    Require(invocations == 0, "Stale approval executed a tool.");
    var resumed = await Collect(runtime.DecideAsync(session.Id, run.Id, decision));
    runtime = CreateRuntime(openStore(), new([]), countedTool);
    var duplicate = await Collect(runtime.DecideAsync(session.Id, run.Id, decision));
    await Reject<ApprovalConflictException>(() =>
        Collect(runtime.DecideAsync(session.Id, run.Id, decision with { Approved = false })));
    var completed = (await runtime.GetAsync(session.Id))!.Runs.Single();
    Require(invocations == 1 && completed.Id == run.Id && completed.Status == "completed" &&
        completed.Decisions.Single() == decision && completed.Tools.Single().Status == "completed" &&
        duplicate.Single().Type == "done" && resumed.Last().Type == "done" &&
        resumed.All(e => e.Execution?.Call.ThoughtSignature is null) &&
        provider.Last!.Messages.Single(m => m.Role == "tool") is { ToolError: false, Call.Id: "approved" },
        "Approval did not resume exactly once or exposed private tool data.");
}

async Task InterruptedAndUnknownRecovery(Func<ISessionStore> openStore)
{
    var store = openStore();
    var initial = NewSession();
    var execution = new ToolExecution(0, approvalCall.Calls!.Single(), "running");
    var interrupted = new AgentRun(Guid.NewGuid(), "fake", "test", DateTimeOffset.UtcNow, "running", []);
    var uncertain = interrupted with
    {
        Id = Guid.NewGuid(), Tools = [execution],
        Continuation = new ToolContinuation(0, 0, [approvalCall], [execution])
    };
    await store.CommitAsync(initial, null, default);

    var invocations = 0;
    var provider = new ScriptedProvider([approvalCall, text]);
    var runtime = CreateRuntime(openStore(), provider, AgentTool.UtcTime with { Execute = (_, _) =>
    {
        invocations++;
        return ValueTask.FromResult("unexpected retry");
    } });
    await Collect(runtime.RunAsync(initial.Id, "seed current composition"));
    var seeded = (await store.GetAsync(initial.Id, default))!;
    var seedRun = seeded.Runs.Single();
    execution = seedRun.Continuation!.Pending[0] with { Status = "running" };
    uncertain = uncertain with { CompositionHash = seedRun.CompositionHash, Tools = [execution],
        Continuation = seedRun.Continuation with { Pending = [execution] } };
    var seededCommit = await store.CommitAsync(seeded with { Runs = [interrupted, uncertain] }, seeded.Revision, default);
    var recovered = (await runtime.GetAsync(initial.Id))!.Runs;
    Require(recovered[0].Status == "interrupted" && recovered[0].EndedAt.HasValue &&
        recovered[1].Status == "needs_reconciliation" && recovered[1].PauseReason == "unknown_tool_result" &&
        recovered[1].Tools.Single().Status == "unknown", "Recovery did not distinguish interrupted and unknown.");
    Require(recovered[0].Revision == interrupted.Revision && recovered[1].Revision == uncertain.Revision + 2,
        "Recovery projection used an unexpected derived revision.");
    var projectedAgain = recovered.Select(RunRecovery.RecoverInterrupted).ToArray();
    Require(projectedAgain[0].Status == "interrupted" && projectedAgain[0].Revision == recovered[0].Revision &&
        projectedAgain[1].Status == "needs_reconciliation" && projectedAgain[1].Revision == recovered[1].Revision,
        "Recovery projection is not idempotent.");
    var listed = (await runtime.ListAsync()).Single(session => session.Id == initial.Id);
    Require(listed.Runs[1].Status == "needs_reconciliation" && listed.Runs[1].Revision == recovered[1].Revision,
        "Session listing did not apply the same recovery projection.");
    var stored = (await store.GetAsync(initial.Id, default))!;
    Require(stored.Revision == seededCommit.Revision && stored.Runs[0].Status == "running" &&
        stored.Runs[0].Revision == interrupted.Revision && stored.Runs[0].EndedAt is null &&
        stored.Runs[1].Status == "running" && stored.Runs[1].Revision == uncertain.Revision,
        "Read-time recovery projection persisted derived state.");
    await Reject<ReconciliationConflictException>(() =>
        Collect(runtime.ContinueAsync(new RunResumeInput(initial.Id, uncertain.Id, uncertain.Revision))));
    var verified = await runtime.ReconcileAsync(initial.Id, uncertain.Id,
        new(Guid.NewGuid(), recovered[1].Revision, execution.OperationId, execution.ArgumentsHash!, false, "Fixture verified no external effect."));
    await Collect(runtime.ContinueAsync(new RunResumeInput(initial.Id, uncertain.Id, verified.Runs[1].Revision)));
    var completed = (await openStore().GetAsync(initial.Id, default))!.Runs[1];
    Require(invocations == 0 && completed.Status == "completed" && completed.Continuation is null &&
        completed.Tools.Single().Status == "not_applied" && completed.Reconciliations.Single().Original.Status == "unknown" &&
        provider.Last!.Messages.Single(m => m.Role == "tool") is { ToolError: true, Call.Id: "approved" },
        "An unknown operation was retried or its outcome was lost.");
}

async Task VerifySqliteImport()
{
    var source = Path.Combine(directory, "import");
    Directory.CreateDirectory(source);
    var database = Path.Combine(directory, "import.db");
    var ids = new[] { Guid.NewGuid(), Guid.NewGuid() }.OrderBy(id => id.ToString()).ToArray();
    var started = DateTimeOffset.UtcNow;
    var call = new ModelCall(Guid.NewGuid(), 0, "fake", "alias", started)
    {
        ResponseModel = "fake",
        Usage = new(100, 20, 30, 10)
    };
    call = call with { Cost = UsageRate.Estimate([
        new("fake", "fake", "USD", "v1", started.AddDays(-1), 2, 10, 1, 3),
        new("fake", "fake", "USD", "v2", started.AddDays(1), 100, 100)
    ], call) };
    Require(call.Cost == new ModelCost(0.00038m, "USD", "v1"), "Incorrect effective rate or cache pricing.");
    var run = new AgentRun(Guid.NewGuid(), "fake", "test", started, "completed", [])
    {
        ModelCalls = [call],
        Tools = [new(0, approvalCall.Calls!.Single(), "completed") { SourceModelCallId = call.Id }],
        ToolMessages = [new("tool", "saved result")],
        EndedAt = started
    };
    var first = NewSession() with { Id = ids[0], Revision = 7, Runs = [run], Messages = [text] };
    var last = NewSession() with { Id = ids[1] };
    await File.WriteAllTextAsync(Path.Combine(source, first.Id + ".json"),
        System.Text.Json.JsonSerializer.Serialize(first));
    var incomplete = Path.Combine(source, last.Id + ".json");
    await File.WriteAllTextAsync(incomplete, "{");
    var target = new SqliteSessionStore(database);
    await Reject<System.Text.Json.JsonException>(() => target.ImportJsonAsync(source));
    Require((await new SqliteSessionStore(database).ListAsync(default)).Single().Id == first.Id,
        "Interrupted import lost its first committed snapshot.");
    await File.WriteAllTextAsync(incomplete, System.Text.Json.JsonSerializer.Serialize(last));
    target = new SqliteSessionStore(database);
    Require(await target.ImportJsonAsync(source) == 1 && await target.ImportJsonAsync(source) == 0,
        "Import retry duplicated a snapshot or missed the remaining input.");
    var startChild = new System.Diagnostics.ProcessStartInfo("dotnet")
    {
        RedirectStandardOutput = true,
        UseShellExecute = false
    };
    startChild.ArgumentList.Add(typeof(RefactoringContracts).Assembly.Location);
    startChild.ArgumentList.Add("sqlite-crash");
    startChild.ArgumentList.Add(database);
    using var child = System.Diagnostics.Process.Start(startChild)!;
    try
    {
        Require(await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) == "transaction-open",
            "Crash fixture did not reach the open SQLite write transaction.");
    }
    finally
    {
        if (!child.HasExited) child.Kill();
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
    }
    target = new SqliteSessionStore(database);
    var imported = (await target.GetAsync(first.Id, default))!;
    Require((await target.ListAsync(default)).Length == 2 && imported.Revision == 7 &&
        imported.Messages.Single().Text == text.Text, "Import changed snapshot history or revision.");
    var queries = new SessionQueries(target);
    var recovered = (await queries.GetRunAsync(first.Id, run.Id))!;
    Require(recovered.Status == "completed" && recovered.EndedAt == started &&
        recovered.ToolMessages.Single().Text == "saved result" && recovered.Tools.Single().SourceModelCallId == call.Id,
        "A process exit changed committed tool results or terminal state.");
    var model = recovered.ModelCalls.Single();
    Require(model.Id == call.Id && model.Cost == call.Cost, "Query changed call identity or stored pricing.");
    var usage = await new UsageQueries(queries).QueryAsync(started.AddMinutes(-1), started.AddMinutes(1),
        "fake", "fake", first.Id, TimeZoneInfo.Utc, "day", 0, default);
    var json = System.Text.Json.JsonSerializer.SerializeToElement(usage);
    Require(json.GetProperty("callCount").GetInt32() == 1 &&
        json.GetProperty("summary").GetProperty("cost").GetProperty("USD").GetDecimal() == 0.00038m,
        "Usage query did not aggregate the original call cost.");
    Require(await target.DeleteAsync(first.Id, default) && await target.ImportJsonAsync(source) == 0 &&
        await target.GetAsync(first.Id, default) is null, "Rerunning import resurrected a deleted session.");
}

async Task VerifyLegacyJson()
{
    var session = NewSession();
    var json = System.Text.Json.JsonSerializer.SerializeToNode(session)!.AsObject();
    json.Remove(nameof(AgentSession.Revision));
    await File.WriteAllTextAsync(Path.Combine(directory, session.Id + ".json"), json.ToJsonString());
    var store = new FileSessionStore(directory);
    var legacy = (await store.GetAsync(session.Id, default))!;
    Require(legacy.Revision == 0 && legacy.Plan.Id == session.Plan.Id &&
        (await store.CommitAsync(legacy, 0, default)).Revision == 1, "Legacy snapshot could not be upgraded.");
}

async Task VerifyComposition()
{
    var log = new List<string>();
    var provider = new ScriptedProvider([new("assistant", "evidence notes"), text]);
    var store = new FileSessionStore(directory);
    HarnessBuilder Configure(ScriptedProvider next) => new HarnessBuilder()
        .AddModels([new("fake", next)], [new("fake", "fake", "fake")]);

    var builder = Configure(provider).AddModule(new ApplicationHarnesses(false));
    var names = new[] { "utc_time" };
    builder.AddPreset(new("custom", "Custom", "", names, 2) { RequiredTools = names });
    names[0] = "changed";
    foreach (var label in new[] { "outer", "inner" })
    {
        builder.UseRun((_, next, ct) => ObserveRun(label, next, ct));
        builder.UseModel(async (request, onDelta, next, ct) =>
        {
            log.Add("model+" + label);
            try { return await next(request, onDelta, ct); }
            finally { log.Add("model-" + label); }
        });
        builder.UseTool(async (tool, input, next, ct) =>
        {
            log.Add("tool+" + label);
            try { return await next(input, ct); }
            finally { log.Add("tool-" + label); }
        });
    }

    var runtime = builder.Build(store);
    Require(runtime.ListHarnesses().Select(preset => preset.Id)
        .SequenceEqual(["general", "research", "research-brief", "coding", "custom"]), "Preset registration changed.");
    Require(runtime.ListHarnesses().Last().ToolNames.Single() == "utc_time", "Plan references mutable input.");
    var missing = await runtime.CreateAsync("fake", null, "custom");
    await Reject<InvalidOperationException>(() => Collect(runtime.RunAsync(missing.Id, "missing tool")));
    Require(!runtime.IsRunning(missing.Id) && log.SequenceEqual(["run+outer", "run+inner", "run-inner", "run-outer"]),
        "Run middleware did not release after an exception.");
    log.Clear();
    var research = await runtime.CreateAsync("fake", null, "research-brief");
    await Collect(runtime.RunAsync(research.Id, "research"));
    Require(provider.Last!.Messages.Any(message => message.Text == "Output from stage evidence:\nevidence notes") &&
        provider.Last.Tools.Count == 0 &&
        log.SequenceEqual(["run+outer", "run+inner", "model+outer", "model+inner", "model-inner", "model-outer",
            "model+outer", "model+inner", "model-inner", "model-outer", "run-inner", "run-outer"]),
        "Research Brief input, whitelist, or middleware order changed.");

    var command = MinGo.Agents.Tools.WorkspaceTools.CommandToolName;
    var pending = new AgentMessage("assistant", "") { Calls = [new("command", command, "{}")] };
    var invocations = 0;
    var commandTool = AgentTool.UtcTime with
    {
        Definition = AgentTool.UtcTime.Definition with { Name = command },
        Execute = (_, _) => { invocations++; return ValueTask.FromResult("verified"); }
    };
    var codingBuilder = Configure(new([pending])).AddModule(new ApplicationHarnesses(false))
        .AddTools([commandTool]).RequireApproval(call => call.Name == command);
    runtime = codingBuilder.Build(store);
    var coding = await runtime.CreateAsync("fake", null, "coding");
    await Collect(runtime.RunAsync(coding.Id, "check"));
    var waiting = (await runtime.GetAsync(coding.Id))!.Runs.Single();
    Require(waiting.Status == "waiting_for_human" && invocations == 0, "Coding policy did not suspend.");
    log.Clear();
    // A saved plan remains authoritative, but replacing the execution pipeline is rejected.
    var resumedProvider = new ScriptedProvider([text]);
    var changed = new HarnessDefinition("coding", "Changed", "new instructions", [], 0) { Version = 2 };
    runtime = Configure(resumedProvider).AddPreset(changed).AddTools([commandTool])
        .UseTool(async (_, input, next, ct) =>
        {
            log.Add("tool enter");
            try { return await next(input, ct); }
            finally { log.Add("tool exit"); }
        })
        .Build(new FileSessionStore(directory));
    await Reject<InvalidOperationException>(() => Collect(runtime.DecideAsync(coding.Id, waiting.Id,
        new(waiting.ApprovalId!.Value, waiting.Revision, true))));
    Require(invocations == 0, "Changed composition executed an approved tool.");
    runtime = codingBuilder.Build(new FileSessionStore(directory));
    runtime.SetModelCatalog(new([new("fake", resumedProvider)], [new("fake", "fake", "fake")]));
    await Collect(runtime.DecideAsync(coding.Id, waiting.Id, new(waiting.ApprovalId!.Value, waiting.Revision, true)));
    var restored = (await runtime.GetAsync(coding.Id))!;
    Require(restored.Plan.Version == 1 && restored.Runs.Single().PlanVersion == 1 && invocations == 1 &&
        log.Count == 0, "Recovery used a changed pipeline or repeated a side effect.");

    var managed = commandTool with
    {
        Definition = commandTool.Definition with { Name = "mcp_managed_contract" }
    };
    var managedCall = new AgentMessage("assistant", "") { Calls = [new("mcp", managed.Definition.Name, "{}")] };
    var registered = true;
    runtime = Configure(new([managedCall])).AddModule(new ApplicationHarnesses(false))
        .AddGeneralTools(() => registered ? [managed] : [])
        .RequireApproval(call => MinGo.Agents.Tools.McpConnection.IsManagedTool(call.Name)).Build(store);
    var general = await runtime.CreateAsync("fake", null, "general");
    await Collect(runtime.RunAsync(general.Id, "check MCP"));
    var mcpWaiting = (await runtime.GetAsync(general.Id))!.Runs.Single();
    Require(mcpWaiting.Status == "waiting_for_human" && invocations == 1,
        "Managed MCP was executed without approval.");
    registered = false;
    Require(runtime.ListTools().All(tool => tool.Name != managed.Definition.Name), "Removed MCP tool is still listed.");
    try
    {
        await Collect(runtime.DecideAsync(general.Id, mcpWaiting.Id,
            new(mcpWaiting.ApprovalId!.Value, mcpWaiting.Revision, true)));
        throw new Exception("Approval accepted a removed MCP tool.");
    }
    catch (InvalidOperationException) { }
    Require(invocations == 1, "A removed MCP tool ran after approval.");

    var failedTool = AgentTool.UtcTime with
    {
        Execute = (_, _) => throw new InvalidOperationException("tool failure")
    };
    log.Clear();
    var failing = builder.AddTools([failedTool]).Build(store);
    var custom = await failing.CreateAsync("fake", null, "custom");
    // Keep the test pipeline and substitute the model via the normal catalog update path.
    failing.SetModelCatalog(new([new("fake", new ScriptedProvider([approvalCall, text]))],
        [new("fake", "fake", "fake")]));
    await Collect(failing.RunAsync(custom.Id, "tool failure"));
    Require((await failing.GetAsync(custom.Id))!.Runs.Single().Tools.Single().Result == "tool failure" &&
        log.SequenceEqual(["run+outer", "run+inner", "model+outer", "model+inner", "model-inner", "model-outer",
            "tool+outer", "tool+inner", "tool-inner", "tool-outer", "model+outer", "model+inner",
            "model-inner", "model-outer", "run-inner", "run-outer"]), "Tool errors or middleware order changed.");

    log.Clear();
    await using (var stream = failing.RunAsync(custom.Id, "early stop").GetAsyncEnumerator())
        Require(await stream.MoveNextAsync() && stream.Current.Type == "run_start", "Run did not start.");
    Require(!failing.IsRunning(custom.Id) && log.SequenceEqual(["run+outer", "run+inner", "run-inner", "run-outer"]),
        "Closing the stream leaked middleware or execution state.");

    using var stopped = new CancellationTokenSource();
    stopped.Cancel();
    log.Clear();
    await Reject<OperationCanceledException>(() => Collect(builder.Build(store).RunAsync(research.Id, "cancel", stopped.Token)));
    Require(log.Count == 0, "An already-cancelled stream entered middleware.");

    async IAsyncEnumerable<AgentEvent> ObserveRun(string label, Func<CancellationToken, IAsyncEnumerable<AgentEvent>> next,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        log.Add("run+" + label);
        try { await foreach (var item in next(ct).WithCancellation(ct)) yield return item; }
        finally { log.Add("run-" + label); }
    }
}

static AgentSession NewSession() => new(Guid.NewGuid(), "initial", "fake", DateTimeOffset.UtcNow, [])
{
    HarnessId = "general",
    Plan = new("general", "General", "", ["utc_time"], 2)
};

static AgentRuntime CreateRuntime(ISessionStore store, ScriptedProvider provider, AgentTool countedTool) =>
    AgentRuntime.CreateDirect(store, [new("fake", provider)], [new("fake", "fake", "fake")], tools: [countedTool],
        harnesses: [NewSession().Plan], options: new() { RequiresApproval = _ => true });

static async Task<List<AgentEvent>> Collect(IAsyncEnumerable<AgentEvent> events)
{
    var collected = new List<AgentEvent>();
    await foreach (var item in events) collected.Add(item);
    return collected;
}

static async Task Reject<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}.");
}

static void Require(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

async Task Verify(AgentLoopEndReason expected, AgentMessage[] replies, int rounds = 3,
    CancellationToken ct = default)
{
    var provider = new ScriptedProvider(replies) { ContextLimits = expected == AgentLoopEndReason.ContextLimit ? new(2, 1) : null };
    var loop = new AgentLoop(provider, new("fake", "fake", "fake"));
    var events = new List<AgentLoopEvent>();
    try
    {
        await foreach (var item in loop.RunAsync(
            new(Guid.NewGuid(), [], new Dictionary<string, AgentTool>()),
            new() { MaxToolRounds = rounds }, ct: ct))
            events.Add(item);
    }
    catch (Exception) when (expected != AgentLoopEndReason.Completed) { }
    if (loop.Snapshot.Result?.Reason != expected)
        throw new Exception($"Expected {expected}, got {loop.Snapshot.Result}.");
    if (expected == AgentLoopEndReason.Completed && (loop.Snapshot.Result.Output != "done" || events.Last().Text != "done"))
        throw new Exception("Stream and final output diverged.");
    if (replies.Length == 2 && (provider.Last?.Messages.Count(m => m.Role == "tool" && m.ToolError) != 2 ||
        !loop.Snapshot.Tools.Select(t => t.Call.Id).SequenceEqual(["one", "two"])))
        throw new Exception("Tool errors were not returned in order.");
    Console.WriteLine(expected);
}

sealed class ScriptedProvider(AgentMessage[] replies) : IModelProvider
{
    public ModelContextLimits? ContextLimits { get; init; }
    private int next;
    public ModelRequest? Last { get; private set; }

    public async Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta,
        CancellationToken cancellationToken)
    {
        Last = request;
        if (next == replies.Length) throw new InvalidOperationException("Provider failure");
        var reply = replies[next++];
        if (onDelta is not null && reply.Text.Length > 0) await onDelta(reply.Text);
        return reply;
    }
}

sealed class BlockingProvider : IModelProvider
{
    private int calls;
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource SecondEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta,
        CancellationToken cancellationToken)
    {
        var signal = Interlocked.Increment(ref calls) == 1 ? Entered : SecondEntered;
        signal.TrySetResult();
        await Release.Task.WaitAsync(cancellationToken);
        if (onDelta is not null) await onDelta("done");
        return new("assistant", "done");
    }
}

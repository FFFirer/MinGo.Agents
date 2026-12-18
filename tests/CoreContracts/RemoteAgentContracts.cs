using MinGo.Agents.Core;
using MinGo.Agents.Harness;
using MinGo.Agents.Hosting;
using MinGo.Agents.Invocation;

internal static class RemoteAgentContracts
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }
    public static async Task VerifyAsync()
    {
        var root = System.IO.Directory.CreateTempSubdirectory("mingo-remote-").FullName;
        try
        {
            foreach (var kind in new[] { "memory", "json", "sqlite" })
            {
                var path = Path.Combine(root, kind); System.IO.Directory.CreateDirectory(path);
                var memory = new InMemorySessionStore(); var memoryLedger = new InMemoryModelCallStore();
                ISessionStore Open() => kind == "memory" ? memory : kind == "json" ? new FileSessionStore(Path.Combine(path, "sessions")) : new SqliteSessionStore(Path.Combine(path, "sessions.db"));
                IModelCallStore Ledger() => kind == "memory" ? memoryLedger : kind == "json" ? new FileModelCallStore(Path.Combine(path, "ledger")) : new SqliteModelCallStore(Path.Combine(path, "sessions.db"));
                var backend = new Backend();
                RemoteAgentSessions Service(ISessionStore? custom = null, string identity = "identity") => new(custom ?? Open(), Ledger(),
                    [new(new("remote", "Remote", "1", backend.Capabilities), identity, new InvocationClient(Path.Combine(path, "claims"), backend))]);
                var service = Service();
                var session = await service.CreateAsync("remote");
                Check(session.ModelId == "" && session.Remote is not null && session.WorkspaceId is null, "Remote session required local model/workspace.");
                var operation = Guid.NewGuid();
                var pending = await service.SubmitAsync(session.Id, operation, "lost", session.Revision);
                Check(pending.Runs.Single().Remote!.State == "pending_confirmation" && backend.Effects == 1, "Lost response inferred completion.");
                backend.Missing = true;
                var restart = Service();
                var again = await restart.SubmitAsync(session.Id, operation, "lost", session.Revision);
                Check(again.Runs.Single().Remote!.State == "pending_confirmation" && backend.Dispatches == 1 && backend.Effects == 1, "Restart re-dispatched.");
                await Reject<RemoteAgentConflictException>(() => restart.SubmitAsync(session.Id, Guid.NewGuid(), "new", again.Revision));
                await Reject<RemoteAgentConflictException>(() => restart.SubmitAsync(session.Id, operation, "different", again.Revision));
                backend.Missing = false;
                var done = await restart.RefreshAsync(session.Id, pending.Runs[0].Id);
                var repeated = await Service().RefreshAsync(session.Id, done.Runs[0].Id);
                Check(done.Runs[0].Status == "completed" && repeated.Messages.Count == 2 && backend.Effects == 1, "Query repeated effect/transcript.");
                Check((await Ledger().ListAsync(session.Id)).Length == 1 && repeated.Runs[0].ModelCalls.Count == 1, "Remote usage duplicated.");
                await ModelCallLedger.RecoverAsync(Ledger());
                Check((await Service().RefreshAsync(session.Id, done.Runs[0].Id)).Runs[0].ModelCalls.Count == 1, "Ledger restart lost remote identity.");
                await Reject<RemoteAgentConflictException>(() => Service(identity: "changed").RefreshAsync(session.Id, done.Runs[0].Id));

                // No query capability means no network lookup and a local evidence-only resolution.
                var blindBackend = new Backend { Capabilities = new(false, false) { Query = false, Resume = false, Cancel = false } };
                RemoteAgentSessions Blind() => new(Open(), Ledger(), [new(new("blind", "Blind", "1", blindBackend.Capabilities), "blind", new InvocationClient(Path.Combine(path, "blind-claims"), blindBackend))]);
                var blind = await Blind().CreateAsync("blind");
                blind = await Blind().SubmitAsync(blind.Id, Guid.NewGuid(), "lost", blind.Revision);
                blind = await Blind().RefreshAsync(blind.Id, blind.Runs[0].Id);
                Check(blindBackend.Queries == 0 && !blind.Runs[0].Remote!.UsageReported, "Unsupported lookup or fabricated usage.");
                var resolution = new RemoteRunResolution(Guid.NewGuid(), blind.Runs[0].Remote!.InvocationId, blind.Revision, "completed", "External receipt inspected.", "verified");
                var settled = await Blind().ResolveAsync(blind.Id, blind.Runs[0].Id, resolution);
                var same = await Blind().ResolveAsync(blind.Id, blind.Runs[0].Id, resolution);
                Check(settled.Runs[0].Status == "completed" && same.Revision == settled.Revision && blindBackend.Dispatches == 1, "Evidence resolution not idempotent.");
                Check(settled.Runs[0].Remote!.State == "pending_confirmation", "Local resolution fabricated a remote status report.");
                await Reject<RemoteAgentConflictException>(() => Blind().ResolveAsync(blind.Id, blind.Runs[0].Id, resolution with { Evidence = "Different" }));
                Check((await Ledger().ListAsync(blind.Id)).Length == 0, "Local resolution fabricated usage.");

                // Remote waiting, approval, pause, reconciliation and cancellation stay on the original local Run.
                foreach (var prompt in new[] { "paused", "waiting_for_human", "needs_reconciliation", "running" })
                {
                    var current = await service.CreateAsync("remote");
                    current = await service.SubmitAsync(current.Id, Guid.NewGuid(), prompt, current.Revision);
                    var run = current.Runs[0]; var remote = run.Remote!;
                    var command = new RemoteRunCommand(Guid.NewGuid(), prompt == "paused" ? "resume" : prompt == "waiting_for_human" ? "decision" : prompt == "running" ? "cancel" : "reconcile",
                        remote.Revision, remote.ApprovalId, prompt == "waiting_for_human" ? true : null,
                        prompt == "needs_reconciliation" ? "completed" : null, prompt == "needs_reconciliation" ? "Verified receipt" : null);
                    await Reject<SessionRevisionConflictException>(() => service.CommandAsync(current.Id, run.Id, command, current.Revision - 1));
                    var resumed = await service.CommandAsync(current.Id, run.Id, command, current.Revision);
                    var duplicate = await Service().CommandAsync(current.Id, run.Id, command, current.Revision);
                    Check(resumed.Runs.Single().Id == run.Id && duplicate.Revision == resumed.Revision && duplicate.Runs[0].Status is "completed" or "cancelled", "Remote continuation changed local Run/revision.");
                    await Reject<RemoteAgentConflictException>(() => service.CommandAsync(current.Id, run.Id, command with { Kind = "resume" == command.Kind ? "decision" : "resume" }, resumed.Revision));
                }

                // A committed outbox is never re-dispatched after the following snapshot write fails.
                var failing = new FailingStore(Open());
                var failureService = Service(failing);
                var failureSession = await failureService.CreateAsync("remote");
                var before = backend.Dispatches;
                failing.Fail = true;
                await Reject<IOException>(() => failureService.SubmitAsync(failureSession.Id, Guid.NewGuid(), "ok", failureSession.Revision));
                Check(backend.Dispatches == before, "Dispatch occurred before durable intent.");
                failing.Fail = false;
                backend.AfterDispatch = () => failing.Fail = true;
                var failureId = Guid.NewGuid();
                await Reject<IOException>(() => failureService.SubmitAsync(failureSession.Id, failureId, "ok", failureSession.Revision));
                backend.AfterDispatch = null; failing.Fail = false;
                var recovered = await Service().SubmitAsync(failureSession.Id, failureId, "ok", failureSession.Revision);
                Check(recovered.Runs[0].Status == "completed" && backend.Dispatches == before + 1, "Snapshot failure caused a second dispatch.");

                var local = AgentRuntime.CreateDirect(Open(), [], [], options: new() { ModelCalls = Ledger() });
                await Reject<ArgumentException>(async () => { await foreach (var _ in local.RunAsync(session.Id, "forbidden")) { } });
                await Reject<ArgumentException>(() => local.ConfigureWorkspaceAsync(session.Id, null, repeated.Revision));
                await Reject<ArgumentException>(() => local.ConfigureAutoContextAsync(session.Id, true));
                Console.WriteLine($"Remote agents ({kind}): lost response/404/restart query-only, capability/version gates, evidence, original-Run continuation, ledger deduplication and durable intent failure passed.");
            }
        }
        finally { System.IO.Directory.Delete(root, recursive: true); }
    }
    private sealed class FailingStore(ISessionStore inner) : ISessionStore
    {
        public bool Fail;
        public Task<AgentSession[]> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);
        public Task<AgentSession?> GetAsync(Guid id, CancellationToken ct = default) => inner.GetAsync(id, ct);
        public Task<bool> DeleteAsync(Guid id, CancellationToken ct = default) => inner.DeleteAsync(id, ct);
        public Task<AgentSession> CommitAsync(AgentSession session, long? expected, CancellationToken ct = default) => Fail ? throw new IOException("fixture") : inner.CommitAsync(session, expected, ct);
    }
    private sealed class Backend : IInvocationBackend
    {
        public InvocationCapabilities Capabilities { get; set; } = new(false, false) { Approval = true, Reconciliation = true, Inspection = true, ModelCalls = true };
        public int Dispatches, Effects, Queries;
        public bool Missing;
        public Action? AfterDispatch;
        private readonly Dictionary<Guid, InvocationStatus> statuses = [];
        public Task<InvocationStatus?> DispatchAsync(InvocationRequest request, CancellationToken ct)
        {
            Dispatches++;
            var run = request.RunId ?? Guid.NewGuid();
            var state = request.Prompt is "paused" or "waiting_for_human" or "needs_reconciliation" or "running" ? request.Prompt : "completed";
            if (state == "completed") Effects++;
            var status = new InvocationStatus(request.InvocationId, run, state, (request.Revision ?? 0) + 1)
            {
                Output = state == "completed" ? "remote answer" : null,
                Approval = state == "waiting_for_human" ? new(Guid.NewGuid(), "Confirm external action") : null,
                ModelCalls = state == "completed" ? [new(Guid.NewGuid(), 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "completed", 7, 3)] : null
            };
            statuses.Add(request.InvocationId, status); AfterDispatch?.Invoke();
            if (request.Prompt == "lost") throw new HttpRequestException("Lost after accepted");
            return Task.FromResult<InvocationStatus?>(status);
        }
        public Task<InvocationStatus?> QueryAsync(Guid sessionId, Guid id, CancellationToken ct)
        { Queries++; return Task.FromResult(Missing ? null : statuses.GetValueOrDefault(id)); }
        public Task<InvocationStatus?> CancelAsync(Guid sessionId, Guid id, CancellationToken ct)
        { var result = statuses[id] with { State = "cancelled" }; statuses[id] = result; return Task.FromResult<InvocationStatus?>(result); }
    }
}

using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;
using MinGo.Agents.Hosting;
using MinGo.Agents.Tools;

internal static class WorkspaceContracts
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static async Task Drain(IAsyncEnumerable<AgentEvent> events) { await foreach (var _ in events) { } }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new Exception($"Expected {typeof(T).Name}."); }

    public static async Task VerifyAsync()
    {
        var root = Directory.CreateTempSubdirectory("mingo-workspace-").FullName;
        try
        {
            foreach (var backend in new[] { "memory", "json", "sqlite" })
            {
                var directory = Path.Combine(root, backend); Directory.CreateDirectory(directory);
                var memory = new InMemorySessionStore();
                ISessionStore Open() => backend == "memory" ? memory : backend == "json"
                    ? new FileSessionStore(Path.Combine(directory, "sessions")) : new SqliteSessionStore(Path.Combine(directory, "sessions.db"));
                await Switching(Open, Path.Combine(directory, "switch"));
                await RecoveryGates(Open, Path.Combine(directory, "gates"));
                await AdmissionConflict(Open, Path.Combine(directory, "race"));
                Console.WriteLine($"Workspace ({backend}): A/B/None restart, CAS/model preference isolation, stale admission, all recovery gates and frozen binding/rules passed.");
            }
        }
        finally { Directory.Delete(root, true); }
    }
    private static async Task Switching(Func<ISessionStore> open, string root)
    {
        var fixture = new Fixture(root); var runtime = fixture.Build(open());
        var session = await runtime.CreateAsync("model", null, "workspace", fixture.A);
        await runtime.ConfigureContextAsync(session.Id, new(4096, 512));
        session = (await runtime.GetAsync(session.Id))!;
        var original = session;
        session = (await runtime.ConfigureModelAsync(session.Id, "other", null, null, session.Revision))!;
        await Reject<SessionRevisionConflictException>(() => runtime.ConfigureWorkspaceAsync(session.Id, fixture.B, original.Revision));
        var modelRevision = session.Revision;
        session = (await runtime.ConfigureWorkspaceAsync(session.Id, fixture.B, session.Revision))!;
        await Reject<SessionRevisionConflictException>(() => runtime.ConfigureModelAsync(session.Id, "model", null, null, modelRevision));
        Check(session.ModelId == "other" && session.ModelPreferences.ContainsKey("model"), "Workspace selection erased model preferences.");
        await Reject<SessionRevisionConflictException>(() => Drain(runtime.RunAsync(new RunTurnInput(session.Id, "stale turn", modelRevision))));
        Check(fixture.Requests.Count == 0, "A stale turn dispatched a model.");
        await runtime.ConfigureModelAsync(session.Id, "model", null, null, session.Revision);
        session = (await runtime.GetAsync(session.Id))!;
        Check(session.ContextLimits is { WindowTokens: 4096, ReservedOutputTokens: 512 } && session.WorkspaceId == fixture.B,
            "Model restoration overwrote the workspace or its saved context budget.");
        foreach (var selected in new Guid?[] { fixture.A, fixture.B, null, fixture.A })
        {
            runtime = fixture.Build(open()); session = (await runtime.GetAsync(session.Id))!;
            var preferences = JsonSerializer.Serialize(session.ModelPreferences); var context = session.ContextLimits;
            var updated = (await runtime.ConfigureWorkspaceAsync(session.Id, selected, session.Revision))!;
            Check(updated.ContextLimits == context && JsonSerializer.Serialize(updated.ModelPreferences) == preferences,
                "Workspace change touched unrelated configuration.");
            runtime = fixture.Build(open()); session = (await runtime.GetAsync(session.Id))!;
            Check(session.WorkspaceId == selected, "Workspace binding did not survive reopening storage.");
            var lookups = fixture.RuleLookups;
            await Drain(runtime.RunAsync(new RunTurnInput(session.Id, "inspect configuration", session.Revision)));
            var request = fixture.Requests.Last(); var run = (await runtime.GetAsync(session.Id))!.Runs.Last();
            Check(run.Workspace is { } binding && binding.Id == selected && binding.SessionRevision == session.Revision, "Run omitted its selected workspace/revision snapshot.");
            if (selected is null)
                Check(request.Tools.All(tool => !tool.Name.StartsWith("workspace_", StringComparison.Ordinal)) &&
                    fixture.RuleLookups == lookups && run.ProjectRuleSource is null && !(request.SystemPrompt ?? "").Contains("RULE-"),
                    "None resolved file tools or project rules.");
            else
                Check(request.Tools.Any(tool => tool.Name == WorkspaceTools.ReadToolName) &&
                    request.SystemPrompt!.Contains(selected == fixture.A ? "RULE-A" : "RULE-B"), "New run used the previous workspace/rules.");
        }
        session = (await runtime.GetAsync(session.Id))!;
        var failedWriter = fixture.Build(new FailedCommit(open()));
        await Reject<IOException>(() => failedWriter.ConfigureWorkspaceAsync(session.Id, fixture.B, session.Revision));
        var unchanged = (await runtime.GetAsync(session.Id))!;
        Check(unchanged.Revision == session.Revision && unchanged.WorkspaceId == fixture.A,
            "Failed workspace persistence changed the confirmed revision/binding.");
        await Reject<ArgumentException>(() => runtime.ConfigureWorkspaceAsync(session.Id, Guid.NewGuid(), session.Revision));
        await Reject<ArgumentException>(() => runtime.ConfigureWorkspaceAsync(session.Id, Guid.Empty, session.Revision));
        fixture.Enabled = false;
        await Reject<ArgumentException>(() => runtime.ConfigureWorkspaceAsync(session.Id, fixture.B, session.Revision));
        await Drain(runtime.RunAsync(new RunTurnInput(session.Id, "disabled workspace", session.Revision)));
        Check(fixture.Requests.Last().Tools.Count == 0 && !(fixture.Requests.Last().SystemPrompt ?? "").Contains("RULE-A"),
            "Disabled binding fell back to another directory.");
        fixture.Enabled = true;
        Directory.Move(fixture.RootA, fixture.RootA + "-offline");
        session = (await runtime.GetAsync(session.Id))!;
        await Drain(runtime.RunAsync(new RunTurnInput(session.Id, "missing workspace", session.Revision)));
        Check(fixture.Requests.Last().Tools.Count == 0, "Missing binding fell back to the process directory.");
    }
    private static async Task RecoveryGates(Func<ISessionStore> open, string root)
    {
        foreach (var mode in new[] { "running", "approval", "paused", "unknown", "legacy" })
        {
            var fixture = new Fixture(Path.Combine(root, mode)) { Mode = mode };
            var store = open(); var runtime = fixture.Build(store);
            var session = await runtime.CreateAsync("model", null, "workspace", fixture.A);
            using var stop = new CancellationTokenSource();
            var pending = Drain(runtime.RunAsync(new RunTurnInput(session.Id, mode, session.Revision), stop.Token));
            if (mode is "running" or "unknown") await fixture.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (mode == "unknown") { stop.Cancel(); await Reject<OperationCanceledException>(() => pending); }
            else if (mode != "running") await pending;
            session = (await runtime.GetAsync(session.Id))!; var run = session.Runs.Last();
            foreach (var selected in new Guid?[] { fixture.B, null, fixture.A })
                await Reject<SessionBusyException>(() => runtime.ConfigureWorkspaceAsync(session.Id, selected, session.Revision));
            var host = new RunHost(runtime);
            await Reject<SessionBusyException>(() => host.ConfigureWorkspaceAsync(session.Id, fixture.B, session.Revision));
            if (mode == "running") { stop.Cancel(); await Reject<OperationCanceledException>(() => pending); continue; }
            runtime = fixture.Build(open());
            await Reject<SessionBusyException>(() => runtime.ConfigureWorkspaceAsync(session.Id, null, session.Revision));
            if (mode == "unknown")
            {
                Check(run.Status == "needs_reconciliation", "Unknown fixture did not enter reconciliation.");
                var tool = run.Tools.Single();
                session = await runtime.ReconcileAsync(session.Id, run.Id, new(Guid.NewGuid(), run.Revision,
                    tool.OperationId, tool.ArgumentsHash!, true, "Verified the effect file contains exactly one entry.", "effect confirmed"));
                run = session.Runs.Last();
            }
            else if (mode == "legacy")
            {
                run = run with { Workspace = null };
                session = await store.CommitAsync(session with { Runs = session.Runs.Select(item => item.Id == run.Id ? run : item).ToArray() }, session.Revision, default);
            }
            else if (mode == "approval")
            {
                var altered = await store.CommitAsync(session with { WorkspaceId = fixture.B }, session.Revision, default);
                await Reject<ApprovalConflictException>(() => Drain(runtime.DecideAsync(session.Id, run.Id, new(run.ApprovalId!.Value, run.Revision, true))));
                session = await store.CommitAsync(altered with { WorkspaceId = fixture.A }, altered.Revision, default);
                var rootA = fixture.Mapping[fixture.A]; fixture.Mapping[fixture.A] = fixture.RootB;
                await Reject<ApprovalConflictException>(() => Drain(runtime.DecideAsync(session.Id, run.Id, new(run.ApprovalId!.Value, run.Revision, true))));
                fixture.Mapping[fixture.A] = rootA;
            }
            await File.WriteAllTextAsync(Path.Combine(fixture.RootA, "AGENTS.md"), "RULE-A-CHANGED");
            var reads = fixture.RuleLookups; fixture.Finish = true;
            if (run.Status == "waiting_for_human") await Drain(runtime.DecideAsync(session.Id, run.Id, new(run.ApprovalId!.Value, run.Revision, true)));
            else await Drain(runtime.ContinueAsync(session.Id, run.Id, run.Revision));
            var completed = (await runtime.GetAsync(session.Id))!.Runs.Last();
            Check(completed.Status == "completed" && fixture.RuleLookups == reads &&
                fixture.Requests.Last().SystemPrompt!.Contains("RULE-A") && !fixture.Requests.Last().SystemPrompt!.Contains("RULE-A-CHANGED") &&
                fixture.Effects(fixture.RootA) == 1 && fixture.Effects(fixture.RootB) == 0,
                "Recovery changed project rules/paths or repeated an external side effect.");
        }
    }
    private static async Task AdmissionConflict(Func<ISessionStore> open, string root)
    {
        var fixture = new Fixture(root); var inner = open(); var fault = new AdmissionRace(inner, fixture.B);
        var runtime = fixture.Build(fault); var session = await runtime.CreateAsync("model", null, "workspace", fixture.A);
        session = await inner.CommitAsync(session with { Messages = [new("user", new string('x', 9000)), new("assistant", "old"), new("user", "recent"), new("assistant", "answer")],
            ContextLimits = new(2048, 256) }, session.Revision, default);
        fault.Armed = true;
        await Reject<SessionRevisionConflictException>(() => Drain(runtime.RunAsync(new RunTurnInput(session.Id, "must not summarize stale workspace", session.Revision))));
        Check(fixture.Requests.Count == 0 && (await inner.GetAsync(session.Id, default))!.WorkspaceId == fixture.B,
            "Stale admission invoked inference/summary or overwrote a competing configuration.");
    }
    private sealed class AdmissionRace(ISessionStore inner, Guid workspace) : ISessionStore
    {
        public bool Armed;
        public Task<AgentSession[]> ListAsync(CancellationToken ct) => inner.ListAsync(ct);
        public Task<AgentSession?> GetAsync(Guid id, CancellationToken ct) => inner.GetAsync(id, ct);
        public Task<bool> DeleteAsync(Guid id, CancellationToken ct) => inner.DeleteAsync(id, ct);
        public async Task<AgentSession> CommitAsync(AgentSession session, long? revision, CancellationToken ct)
        {
            if (Armed && session.Runs.Any(run => run.Status == "running"))
            {
                Armed = false;
                var current = (await inner.GetAsync(session.Id, ct))!;
                await inner.CommitAsync(current with { WorkspaceId = workspace }, current.Revision, ct);
            }
            return await inner.CommitAsync(session, revision, ct);
        }
    }
    private sealed class FailedCommit(ISessionStore inner) : ISessionStore
    {
        public Task<AgentSession[]> ListAsync(CancellationToken ct) => inner.ListAsync(ct);
        public Task<AgentSession?> GetAsync(Guid id, CancellationToken ct) => inner.GetAsync(id, ct);
        public Task<bool> DeleteAsync(Guid id, CancellationToken ct) => inner.DeleteAsync(id, ct);
        public Task<AgentSession> CommitAsync(AgentSession session, long? revision, CancellationToken ct) =>
            throw new IOException("Injected workspace commit failure.");
    }
    private sealed class Fixture : IModelProvider
    {
        public readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid();
        public readonly string RootA, RootB;
        public readonly Dictionary<Guid, string> Mapping = [];
        public readonly List<ModelRequest> Requests = [];
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Mode = "none"; public bool Finish, Enabled = true; public int RuleLookups;
        public Fixture(string root)
        {
            RootA = Directory.CreateDirectory(Path.Combine(root, "A")).FullName; RootB = Directory.CreateDirectory(Path.Combine(root, "B")).FullName;
            Mapping[A] = RootA; Mapping[B] = RootB;
            File.WriteAllText(Path.Combine(RootA, "AGENTS.md"), "RULE-A"); File.WriteAllText(Path.Combine(RootB, "AGENTS.md"), "RULE-B");
        }
        private string? Root(Guid id) => Enabled && Mapping.TryGetValue(id, out var root) && Directory.Exists(root) ? root : null;
        public int Effects(string root) => File.Exists(Path.Combine(root, "effects")) ? File.ReadAllLines(Path.Combine(root, "effects")).Length : 0;
        public AgentRuntime Build(ISessionStore store) => new HarnessBuilder()
            .AddModels([new("model", (IModelProvider)this)], [new("model", "model", "model"), new("other", "model", "other")])
            .AddTools([]).AddPreset(new("workspace", "Workspace", "", [WorkspaceTools.ReadToolName, "workspace_effect"], Mode == "paused" ? 1 : 3))
            .Build(store, new()
            {
                WorkspaceAvailable = id => Root(id) is not null, WorkspaceIdentity = id => Root(id),
                WorkspaceRules = id => { RuleLookups++; return Root(id) is { } root ? new(Path.Combine(root, "AGENTS.md"), File.ReadAllText(Path.Combine(root, "AGENTS.md"))) : null; },
                WorkspaceTools = id => Root(id) is { } root ? [.. new WorkspaceTools(root).Create(),
                    new(new("workspace_effect", "Append an effect", JsonSerializer.Deserialize<JsonElement>("{\"type\":\"object\",\"additionalProperties\":false}")), async (_, ct) =>
                    {
                        await File.AppendAllTextAsync(Path.Combine(root, "effects"), "once\n", ct);
                        if (Mode == "unknown") { Entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); }
                        return root;
                    })] : [],
                RequiresApproval = _ => Mode is "approval" or "legacy"
            });
        public async Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct)
        {
            Requests.Add(request);
            if (Mode == "running") { Entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); }
            if (Mode != "none" && !Finish && request.Tools.Any(tool => tool.Name == "workspace_effect") &&
                (Mode == "paused" || !request.Messages.Any(message => message.Role == "tool")))
                return new("assistant", "") { Calls = [new(Guid.NewGuid().ToString("N"), "workspace_effect", "{}")] };
            return new("assistant", "done");
        }
    }
}

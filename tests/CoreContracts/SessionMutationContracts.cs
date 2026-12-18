using MinGo.Agents.Core;
using MinGo.Agents.Harness;

internal static class SessionMutationContracts
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new Exception($"Expected {typeof(T).Name}."); }

    public static async Task VerifyAsync()
    {
        var store = new InMemorySessionStore();
        var runtime = new HarnessBuilder()
            .AddModels([new("provider", new IdleProvider())], [new("model", "provider", "model")])
            .AddTools([]).AddPreset(new("general", "General", "", [], 2))
            .Build(store, new());
        var session = await runtime.CreateAsync("model", null, "general");

        var renamed = (await runtime.RenameAsync(session.Id, "  Renamed  "))!;
        Check(renamed.Title == "Renamed" && renamed.Revision == session.Revision + 1,
            "Rename did not trim the title or commit a new revision.");
        Check((await runtime.RenameAsync(Guid.NewGuid(), "missing")) is null, "Renaming a missing session should return null.");
        await Reject<ArgumentException>(() => runtime.RenameAsync(session.Id, "   "));

        // No-op configuration returns the stored session without writing a new revision.
        var revision = renamed.Revision;
        var unchanged = (await runtime.ConfigureAutoContextAsync(session.Id, true))!;
        Check(unchanged.Revision == revision, "Unchanged auto-context policy bumped the revision.");
        var workspaceNoop = (await runtime.ConfigureWorkspaceAsync(session.Id, null, revision))!;
        Check(workspaceNoop.Revision == revision, "Unchanged workspace binding bumped the revision.");

        // Remote sessions cannot be mutated through local session operations.
        var remote = await store.CommitAsync(renamed with
        {
            Remote = new RemoteAgentBinding("backend", "1", "identity", Guid.NewGuid())
        }, renamed.Revision, default);
        await Reject<RemoteSessionOperationException>(() => runtime.RenameAsync(session.Id, "remote"));
        await Reject<RemoteSessionOperationException>(() => runtime.ConfigureContextAsync(session.Id, new(4096, 512)));
        await Reject<RemoteSessionOperationException>(() => runtime.ConfigureModelAsync(session.Id, "model", null));

        // Blocking runs guard rename through the shared mutation template.
        var blocked = remote with
        {
            Remote = null,
            Runs = [new AgentRun(Guid.NewGuid(), "model", "prompt", DateTimeOffset.UtcNow, "waiting_for_human", [])]
        };
        await store.CommitAsync(blocked, remote.Revision, default);
        await Reject<SessionBusyException>(() => runtime.RenameAsync(session.Id, "busy"));
        Console.WriteLine("Session mutations: rename trim/revision, no-op configuration, remote and blocking guards passed.");
    }

    private sealed class IdleProvider : IModelProvider
    {
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta, CancellationToken cancellationToken) =>
            Task.FromResult(new AgentMessage("assistant", "done"));
    }
}

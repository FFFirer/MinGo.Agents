using MinGo.Agents.Harness;

namespace MinGo.Agents.Hosting;

public sealed class SessionQueries(ISessionStore store)
{
    public async Task<AgentSession[]> ListAsync(string? harnessId, CancellationToken ct = default) =>
        (await store.ListAsync(ct)).Where(session => harnessId is null || session.HarnessId == harnessId).ToArray();

    public Task<AgentSession?> GetAsync(Guid id, CancellationToken ct = default) => store.GetAsync(id, ct);

    public async Task<AgentRun?> GetRunAsync(Guid sessionId, Guid runId, CancellationToken ct = default) =>
        (await GetAsync(sessionId, ct))?.Runs.FirstOrDefault(run => run.Id == runId);

    public async Task<AgentSession[]> ReadUsageAsync(Guid? sessionId, CancellationToken ct = default)
    {
        if (sessionId is not { } id) return await store.ListAsync(ct);
        return await GetAsync(id, ct) is { } session ? [session] : [];
    }
}

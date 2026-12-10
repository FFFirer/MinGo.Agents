using MinGo.Agents.Harness;

namespace MinGo.Agents.Hosting;

public sealed class SessionQueries(ISessionStore store, AgentRuntime? runtime = null)
{
    public async Task<AgentSession[]> ListAsync(string? harnessId, CancellationToken ct = default) =>
        (await (runtime?.ListAsync(ct) ?? store.ListAsync(ct))).Where(session => harnessId is null || session.HarnessId == harnessId).ToArray();

    public Task<AgentSession?> GetAsync(Guid id, CancellationToken ct = default) => runtime?.GetAsync(id, ct) ?? store.GetAsync(id, ct);

    public async Task<AgentRun?> GetRunAsync(Guid sessionId, Guid runId, CancellationToken ct = default)
    {
        var run = (await GetAsync(sessionId, ct))?.Runs.FirstOrDefault(run => run.Id == runId);
        return run is null ? null : run with { ModelCalls = (await ReadModelCallsAsync(sessionId, ct))
            .Where(entry => entry.RunId == runId).Select(entry => entry.Call with
            {
                ContextProjection = run.ModelCalls.FirstOrDefault(call => call.Id == entry.Call.Id)?.ContextProjection ?? entry.Call.ContextProjection
            }).OrderBy(call => call.StartedAt).ToArray() };
    }

    public async Task<ModelCallEntry[]> ReadModelCallsAsync(Guid? sessionId, CancellationToken ct = default) =>
        runtime is not null ? await runtime.ReadModelCallsAsync(sessionId, ct)
            : ModelCallLedger.FromSnapshots(await ReadUsageAsync(sessionId, ct)).DistinctBy(entry => entry.Call.Id).ToArray();

    public async Task<AgentSession[]> ReadUsageAsync(Guid? sessionId, CancellationToken ct = default)
    {
        if (sessionId is not { } id) return await store.ListAsync(ct);
        return await GetAsync(id, ct) is { } session ? [session] : [];
    }
}

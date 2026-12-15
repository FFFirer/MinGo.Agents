using MinGo.Agents.Invocation;

namespace MinGo.Agents.Hosting;

public sealed class LocalInvocationBackend(RunHost host) : IInvocationBackend
{
    public InvocationCapabilities Capabilities { get; } = new(true, true);

    public async Task<InvocationStatus?> DispatchAsync(InvocationRequest request, CancellationToken ct)
    {
        var existing = await QueryAsync(request.SessionId, request.InvocationId, ct);
        if (existing is not null) return existing;
        if (!host.Invoke(request.SessionId, request.InvocationId, request.Prompt, request.RunId, request.Revision, request.TaskId))
            return new(request.InvocationId, request.RunId, "rejected");
        return await QueryAsync(request.SessionId, request.InvocationId, ct);
    }

    public async Task<InvocationStatus?> QueryAsync(Guid sessionId, Guid invocationId, CancellationToken ct)
    {
        var execution = host.Find(sessionId, invocationId)?.Status();
        var session = await host.GetAsync(sessionId, ct);
        var run = session?.Runs.FirstOrDefault(item => item.InvocationIds.Contains(invocationId));
        if (execution is null && run is null) return null;
        var state = execution is { Terminal: null } ? "running" :
            execution?.Terminal?.Type == "stopped" ? "cancelled" :
            execution?.Terminal?.Type == "error" ? "error" :
            run?.Status ?? execution?.Terminal?.Type ?? "running";
        var result = new InvocationStatus(invocationId, run?.Id, state, run?.Revision) {
            Output = run?.Output,
            InteractionKind = run?.Interactions.LastOrDefault(i => i.Status == "pending")?.Kind
        };
        return run?.TaskId is null ? result : InvocationTaskProjection.FromLocal(run, result);
    }

    public Task<InvocationStatus?> CancelAsync(Guid sessionId, Guid invocationId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        host.Stop(sessionId, invocationId);
        return QueryAsync(sessionId, invocationId, ct);
    }
}

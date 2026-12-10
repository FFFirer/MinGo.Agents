namespace MinGo.Agents.Harness;

public sealed partial class AgentRuntime
{
    public async Task<AgentSession?> ConfigureWorkspaceAsync(Guid id, Guid? workspaceId, long expectedRevision, CancellationToken ct = default)
    {
        if (expectedRevision < 0 || workspaceId == Guid.Empty) throw new ArgumentException("Invalid workspace or session revision.");
        using var operation = operations.Enter(id);
        var session = await store.GetAsync(id, ct);
        if (session is null) return null;
        RequireLocal(session);
        if (session.Runs.Any(RunRecovery.IsBlocking)) throw new SessionBusyException();
        RequireRevision(session, expectedRevision);
        var effective = ForPlan(session.Plan);
        if (workspaceId is { } selected && !(effective.options.WorkspaceAvailable?.Invoke(selected)
            ?? (effective.options.WorkspaceTools?.Invoke(selected).Count > 0)))
            throw new ArgumentException("The selected workspace is unavailable.");
        if (session.WorkspaceId == workspaceId) return session;
        return await store.CommitAsync(session with { WorkspaceId = workspaceId, UpdatedAt = DateTimeOffset.UtcNow }, expectedRevision, ct);
    }

    private static void RequireRevision(AgentSession session, long? revision)
    {
        if (revision is < 0) throw new ArgumentOutOfRangeException(nameof(revision));
        if (revision is { } expected && expected != session.Revision)
            throw new SessionRevisionConflictException(session.Id, expected, session.Revision);
    }
}

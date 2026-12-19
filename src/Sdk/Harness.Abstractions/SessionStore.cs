namespace MinGo.Agents.Harness;

public interface ISessionStore
{
    /// <summary>Returns persisted session snapshots; runtime interruption-recovery projection is applied by the SDK
    /// on read copies and is never persisted by store reads.</summary>
    Task<AgentSession[]> ListAsync(CancellationToken ct);
    /// <summary>Returns the persisted session snapshot (or null); runtime interruption-recovery projection is applied
    /// by the SDK on read copies and is never persisted by store reads.</summary>
    Task<AgentSession?> GetAsync(Guid id, CancellationToken ct);

    /// <summary>Atomically commits the complete session, including messages, runs and checkpoints.
    /// A null expected revision requires a new session. Legacy sessions start at revision zero.
    /// The returned snapshot has the committed revision.</summary>
    Task<AgentSession> CommitAsync(AgentSession session, long? expectedRevision, CancellationToken ct);

    Task<bool> DeleteAsync(Guid id, CancellationToken ct);
}

public sealed class SessionRevisionConflictException(Guid sessionId, long? expected, long? actual)
    : InvalidOperationException($"Session {sessionId} revision conflict (expected {expected}, actual {actual}).")
{
    public Guid SessionId { get; } = sessionId;
    public long? ExpectedRevision { get; } = expected;
    public long? ActualRevision { get; } = actual;
}

/// <summary>Identifies the existing session and run to resume at a specific run revision.</summary>
public sealed record RunResumeInput(Guid SessionId, Guid RunId, int Revision);

/// <summary>Starts a new turn only against the session revision the caller observed.</summary>
public sealed record RunTurnInput(Guid SessionId, string Prompt, long ExpectedRevision)
{
    public SkillSelection? Skill { get; init; }
    public IReadOnlyList<MinGo.Agents.Core.AgentAttachment> Attachments { get; init; } = [];
    public string? TaskId { get; init; }
}

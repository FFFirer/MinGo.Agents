namespace MinGo.Agents.Harness;

public sealed class RemoteSessionOperationException() : ArgumentException("This operation belongs to the complete remote agent.");

/// <summary>Immutable directory identity; endpoints and credentials belong to the host, never the session.</summary>
public sealed record RemoteAgentBinding(string BackendId, string Version, string Identity, Guid SessionId);
public sealed record RemoteAgentRun(Guid InvocationId, Guid? RunId = null, int? Revision = null)
{
    public RemoteTaskResult? TaskResult { get; init; }
    public IReadOnlyList<RemoteTaskEvidence>? TaskEvidence { get; init; }
    public string State { get; init; } = "pending_confirmation";
    public Guid? ApprovalId { get; init; }
    public string? ApprovalSummary { get; init; }
    public string? Inspection { get; init; }
    public bool UsageReported { get; init; }
    public RemoteRunResolution? Resolution { get; init; }
    public IReadOnlyList<RemoteRunCommand> Commands { get; init; } = [];
}
public sealed record RemoteRunCommand(Guid Id, string Kind, int? Revision = null, Guid? DecisionId = null,
    bool? Approved = null, string? Outcome = null, string? Evidence = null, string? Output = null);
public sealed record RemoteRunResolution(Guid Id, Guid InvocationId, long Revision, string Outcome, string Evidence, string? Output = null);
public sealed record RemoteTaskEvidence(string Id, string Kind, Guid RunId, string Reference, string Description);
public sealed record RemoteTaskResult(string State, string? Summary, IReadOnlyList<RemoteTaskEvidence> Evidence);

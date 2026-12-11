namespace MinGo.Agents.Invocation;

/// <summary>Public execution evidence associated with an actual remote/local Run, not a model's completion claim.</summary>
public sealed record InvocationEvidence(string Id, string Kind, Guid RunId, string Reference, string Description);
public sealed record InvocationTaskResult(string State, string? Summary, IReadOnlyList<InvocationEvidence> Evidence);

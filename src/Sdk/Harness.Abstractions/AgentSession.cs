using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

public sealed record AgentSession(Guid Id, string Title, string ModelId,
    DateTimeOffset UpdatedAt, IReadOnlyList<AgentMessage> Messages)
{
    public long Revision { get; init; }
    public SessionContextSummary? ContextSummary { get; init; }
    public IReadOnlyList<AgentRun> Runs { get; init; } = [];
    public required HarnessDefinition Plan { get; init; }
    public required string HarnessId { get; init; }
    public string? ReasoningEffort { get; init; }
    public ModelContextLimits? ContextLimits { get; init; }
    public Guid? WorkspaceId { get; init; }
    public ModelRouteBinding? Route { get; init; }
    public IReadOnlyDictionary<string, SessionModelPreference> ModelPreferences { get; init; } = new Dictionary<string, SessionModelPreference>();
}

public sealed record SessionModelPreference(string? ReasoningEffort, ModelContextLimits? ContextLimits, ModelRouteBinding? Route);

public sealed record SessionContextSummary(string Text, int MessageCount, DateTimeOffset CreatedAt);
public sealed record SessionContextSnapshot(DateTimeOffset CreatedAt, long Revision, ContextProjection Projection, SessionContextSummary? Summary, bool CanCompress);

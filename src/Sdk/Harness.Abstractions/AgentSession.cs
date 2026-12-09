using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

public sealed record AgentSession(Guid Id, string Title, string ModelId,
    DateTimeOffset UpdatedAt, IReadOnlyList<AgentMessage> Messages)
{
    public long Revision { get; init; }
    public IReadOnlyList<AgentRun> Runs { get; init; } = [];
    public required HarnessDefinition Plan { get; init; }
    public required string HarnessId { get; init; }
    public string? ReasoningEffort { get; init; }
    public ModelContextLimits? ContextLimits { get; init; }
    public Guid? WorkspaceId { get; init; }
    public ModelRouteBinding? Route { get; init; }
}

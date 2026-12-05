using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

public sealed record AgentSession(Guid Id, string Title, string ModelId,
    DateTimeOffset UpdatedAt, IReadOnlyList<AgentMessage> Messages)
{
    public IReadOnlyList<AgentRun> Runs { get; init; } = [];
    public HarnessPreset? Plan { get; init; }
    public string? PresetId { get; init; }
    public string? ReasoningEffort { get; init; }
    public Guid? WorkspaceId { get; init; }
    public ModelRouteBinding? Route { get; init; }
}

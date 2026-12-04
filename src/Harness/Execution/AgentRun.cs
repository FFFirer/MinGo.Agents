using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

public sealed record AgentRun(Guid Id, string ModelId, string Input, DateTimeOffset StartedAt,
    string Status, IReadOnlyList<ToolExecution> Tools, string? Output = null, DateTimeOffset? EndedAt = null)
{
    public IReadOnlyList<HarnessStageRun> Stages { get; init; } = [];
    public string? TaskId { get; init; }
    public string? TraceId { get; init; }
    public IReadOnlyList<ModelCall> ModelCalls { get; init; } = [];
    public int? AssistantMessageIndex { get; init; }
}

public sealed record HarnessStageRun(string Id, string Name, string Status, DateTimeOffset StartedAt)
{
    public DateTimeOffset? EndedAt { get; init; }
}

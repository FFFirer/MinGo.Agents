using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

public sealed record AgentEvent(string Type, string? Text = null)
{
    public string? StageId { get; init; }
    public Guid? RunId { get; init; }
    public ToolExecution? Execution { get; init; }
}

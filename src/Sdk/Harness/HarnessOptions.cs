using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

/// <summary>Host capabilities and policies shared by runs; registered objects remain host-owned.</summary>
public sealed record HarnessOptions
{
    public TurnAdmission? Admission { get; init; }
    public Func<Guid, IReadOnlyList<AgentTool>>? WorkspaceTools { get; init; }
    public Func<Guid, ProjectRules?>? WorkspaceRules { get; init; }
    public Func<IReadOnlyList<AgentTool>>? GeneralTools { get; init; }
    public Func<ModelCall, ModelCost?>? Price { get; init; }
    public Func<ToolCall, bool>? RequiresApproval { get; init; }
}

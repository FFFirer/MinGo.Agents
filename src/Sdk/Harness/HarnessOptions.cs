using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

/// <summary>Host capabilities and policies shared by runs; registered objects remain host-owned.</summary>
public sealed record HarnessOptions
{
    internal bool BuilderApproval { get; init; }
    public IModelCallStore? ModelCalls { get; init; }
    /// <summary>Increment when host callbacks or their captured configuration change execution semantics.</summary>
    public string CompositionVersion { get; init; } = "1";
    internal LegacyBuilderCompatibility? LegacyBuilder { get; init; }
    /// <summary>Declarative identity of the host approval predicate; bump its version when captured semantics change.</summary>
    public HarnessComponent? RequiresApprovalComponent { get; init; }
    /// <summary>Declarative identity of the host general-tools callback; bump its version when captured semantics change.</summary>
    public HarnessComponent? GeneralToolsComponent { get; init; }
    /// <summary>Declarative identity of the host workspace-tools callback; bump its version when captured semantics change.</summary>
    public HarnessComponent? WorkspaceToolsComponent { get; init; }
    /// <summary>Declarative identity of the host skill authorization callback; bump its version when captured semantics change.</summary>
    public HarnessComponent? AllowSkillComponent { get; init; }
    /// <summary>Receives policy diagnostic codes only; callback failures are isolated.</summary>
    public Action<string>? PolicyDiagnostic { get; init; }
    public TurnAdmission? Admission { get; init; }
    public ISkillSource? Skills { get; init; }
    /// <summary>Host authorization, evaluated on listing, new loads and recovery. May restrict by
    /// session.Plan, including Profile. Version changes to captured policy through CompositionVersion.</summary>
    public Func<AgentSession, SkillDescriptor, bool>? AllowSkill { get; init; }
    public Func<Guid, IReadOnlyList<AgentTool>>? WorkspaceTools { get; init; }
    public Func<Guid, ProjectRules?>? WorkspaceRules { get; init; }
    /// <summary>Validates workspace selection without invoking its tools.</summary>
    public Func<Guid, bool>? WorkspaceAvailable { get; init; }
    /// <summary>Stable identity of the directory/resource behind a workspace ID. Changes block old runs.</summary>
    public Func<Guid, string?>? WorkspaceIdentity { get; init; }
    public Func<IReadOnlyList<AgentTool>>? GeneralTools { get; init; }
    public Func<ModelCall, ModelCost?>? Price { get; init; }
    public Func<ToolCall, bool>? RequiresApproval { get; init; }
}

using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

public sealed record AgentRun(Guid Id, string ModelId, string Input, DateTimeOffset StartedAt,
    string Status, IReadOnlyList<ToolExecution> Tools, string? Output = null, DateTimeOffset? EndedAt = null)
{
    public IReadOnlyList<AgentAttachment> Attachments { get; init; } = [];
    public RemoteAgentRun? Remote { get; init; }
    public IReadOnlyList<HarnessStageRun> Stages { get; init; } = [];
    public IReadOnlyList<AgentMessage> ToolMessages { get; init; } = [];
    public string? PlanId { get; init; }
    public string? CompositionHash { get; init; }
    public ModelContextLimits? ContextLimits { get; init; }
    public int? PlanVersion { get; init; }
    public HumanInteraction[] Interactions { get; init; } = [];
    public Guid? ApprovalId { get; init; }
    public int Revision { get; init; }
    public ToolContinuation? Continuation { get; init; }
    public int? ToolRoundBudget { get; init; }
    public string? PauseReason { get; init; }
    public string? FailureCode { get; init; }
    public int StageIndex { get; init; }
    public IReadOnlyList<StageOutput> StageOutputs { get; init; } = [];
    public IReadOnlyList<ApprovalDecision> Decisions { get; init; } = [];
    public IReadOnlyList<ToolReconciliation> Reconciliations { get; init; } = [];
    public IReadOnlyList<Guid> InvocationIds { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? TurnExecutionId { get; init; }
    public string? TaskId { get; init; }
    public string? TraceId { get; init; }
    public IReadOnlyList<ModelCall> ModelCalls { get; init; } = [];
    public string? ProjectRuleSource { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SkillSnapshot? SkillSnapshot { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SkillDescriptor? Skill { get; init; }
    public string? ProjectRuleText { get; init; }
    public RunWorkspaceBinding? Workspace { get; init; }
    public IReadOnlyList<string> AppliedSteering { get; init; } = [];
    public int? AssistantMessageIndex { get; init; }

    public AgentRun WithLegacyApproval()
    {
        if (Interactions.Length != 0 || Status != "waiting_for_human" || ApprovalId is not { } approval ||
            Continuation?.Pending.FirstOrDefault() is not { Prepared: true, ArgumentsHash: not null } tool) return this;
        return this with { Interactions = [new(approval, "approval", Revision, tool.OperationId, tool.ArgumentsHash,
            tool.Call.Name, StartedAt, null)] };
    }

    /// <summary>Removes trusted recovery data and raw tool results before exposing this run.</summary>
    public AgentRun ForPublicView() => this with
    {
        Attachments = Attachments.Select(a => a with { Data = "" }).ToArray(),
        Interactions = WithLegacyApproval().Interactions.Select(i => i.Public()).ToArray(),
        Continuation = null, ToolMessages = [], ProjectRuleText = null, SkillSnapshot = null,
        ProjectRuleSource = ProjectRuleSource is null ? null : ProjectRules.PublicSource,
        Tools = Tools.Select(tool => tool.ForPublicView()).ToArray(),
        Reconciliations = Reconciliations.Select(record => record.ForPublicView()).ToArray()
    };
}

public sealed record HarnessStageRun(string Id, string Name, string Status, DateTimeOffset StartedAt)
{
    public DateTimeOffset? EndedAt { get; init; }
}

public sealed record ProjectRules(string Source, string Text)
{
    // Stored runs can contain absolute host paths, including snapshots created before this projection.
    public const string PublicSource = "AGENTS.md";
}
public sealed record RunWorkspaceBinding(Guid? Id, string? Identity, long SessionRevision);

public sealed record ApprovalDecision(Guid Id, int Revision, bool Approved)
{
    public string? OperationId { get; init; }
    public string? ArgumentsHash { get; init; }
}
public sealed record StageOutput(string StageId, string Text);

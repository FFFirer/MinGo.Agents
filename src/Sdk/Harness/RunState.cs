using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

/// <summary>Mutable state of one ExecuteAsync invocation, shared by validation, journaling and stage execution.</summary>
internal sealed class RunState(HarnessRunRequest request)
{
    public HarnessRunRequest Request { get; } = request;
    public Guid Id => Request.SessionId;
    public Guid? ResumeId => Request.RunId;
    public ApprovalDecision? Decision { get; set; } = request.Decision;
    public HumanInteraction? Accepted { get; set; }
    public AgentSession? Session { get; set; }
    public AgentRun? Previous { get; set; }
    public AgentRun? Run { get; set; }
    public long? CommittedRevision { get; set; }
    public string? AdmittedProvider { get; set; }
    public string TraceStatus { get; set; } = "interrupted";
    public HarnessDefinition? Preset { get; set; }
    public IReadOnlyDictionary<string, AgentTool>? AllowedTools { get; set; }
    public SkillSnapshot? Skill { get; set; }
    public AgentModel? Model { get; set; }
    public IModelProvider? Provider { get; set; }
    public string Input { get; set; } = "";
    public IReadOnlyList<AgentAttachment> Attachments { get; set; } = [];
    public List<ModelCall> ModelCalls { get; } = [];
    public List<ToolExecution> Executions { get; } = [];
    public List<HarnessStageRun> Stages { get; } = [];
    public List<StageOutput> StageOutputs { get; } = [];
    public List<AgentMessage> History { get; set; } = [];
    public IReadOnlyList<AgentMessage> ToolMessages { get; set; } = [];
    public string Output { get; set; } = "";
    public bool StreamingOutput { get; set; }
    public int StageIndex { get; set; }
    public string? CurrentStageId { get; set; }
    public bool Saved { get; set; }
    public AgentLoop? Loop { get; set; }
}

namespace MinGo.Agents.Core;

/// <summary>Data consumed by the loop. SessionId is required by provider session affinity.</summary>
public sealed record AgentLoopInput(Guid SessionId, IReadOnlyList<AgentMessage> Messages,
    IReadOnlyDictionary<string, AgentTool> Tools);

/// <summary>Execution policy, independent of persisted progress and host identity.</summary>
public sealed record AgentLoopOptions
{
    public int MaxToolRounds { get; init; } = 3;
    public bool FinishWithoutTools { get; init; } = true;
    public bool PauseAtBudget { get; init; }
    public string? ReasoningEffort { get; init; }
    public ModelContextLimits? ContextLimits { get; init; }
    public bool AllowHistoryTrimming { get; init; } = true;
    public int? CurrentTurnStartIndex { get; init; }
    public Guid? RunId { get; init; }
    public System.Diagnostics.ActivityContext? TraceParent { get; init; }
    public int? TraceStageIndex { get; init; }
}

/// <summary>Host behavior invoked at execution boundaries.</summary>
public sealed record AgentLoopActions
{
    public Func<ModelCall, CancellationToken, Task>? RecordModelCall { get; init; }
    public Func<AgentLoopSnapshot, CancellationToken, Task>? Checkpoint { get; init; }
    public Func<ToolCall, bool>? RequiresApproval { get; init; }
    public PrepareToolExecution? PrepareTool { get; init; }
    public Func<string?>? TakeSteering { get; init; }
}

/// <summary>Persisted progress and an optional decision for its first pending tool.
/// Null means recovery without an approval decision.</summary>
public sealed record AgentLoopResume(ToolContinuation Continuation, bool? Approved = null)
{
    public string? AnswerOperationId { get; init; }
    public QuestionAnswer[]? Answers { get; init; }
    public string? RejectionReason { get; init; }
}

/// <summary>Execution facts. The host adds run and stage identity when publishing events.</summary>
public sealed record AgentLoopEvent(string Type, string? Text = null)
{
    public ToolExecution? Execution { get; init; }
    /// <summary>Parsed, non-empty questions carried by interaction_required events.</summary>
    public UserInput? UserInput { get; init; }
}

/// <summary>Execution state used by observers and durable checkpoints. Protocol-private data stays internal to hosts.</summary>
public sealed record AgentLoopSnapshot(string Output, IReadOnlyList<ModelCall> ModelCalls,
    IReadOnlyList<ToolExecution> Tools, IReadOnlyList<AgentMessage> ToolMessages,
    ToolContinuation? Progress, ToolContinuation? Continuation, AgentLoopResult? Result)
{
    public string? FailureCode { get; init; }
}

public class AgentExecutionException(string code) : InvalidOperationException($"Execution policy failed ({code}).")
{
    public string Code { get; } = code;
}

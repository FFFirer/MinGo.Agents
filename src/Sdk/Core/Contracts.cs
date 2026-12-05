namespace MinGo.Agents.Core;

public sealed record AgentMessage(string Role, string Text, ToolCall? Call = null)
{
    public IReadOnlyList<ToolCall>? Calls { get; init; }
    internal IReadOnlyList<ToolCall> ToolCalls => Calls ?? (Call is { } call ? [call] : []);
    public bool ToolError { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public ModelResponseMetadata? ModelResponse { get; init; }
}
public sealed record ModelResponseMetadata(ModelUsage? Usage, string? ResponseModel, string? UpstreamId,
    string? FinishReason = null, double? FirstOutputMs = null);

public sealed record ModelRequest(Guid SessionId, string? SystemPrompt, IReadOnlyList<AgentMessage> Messages,
    IReadOnlyList<AgentToolDefinition> Tools)
{
    public string? ReasoningEffort { get; init; }
}

public sealed record AgentModel(string Id, string Provider, string Name)
{
    public IReadOnlyList<string> ReasoningEfforts { get; init; } = [];
    public string? DefaultReasoningEffort { get; init; }
}
public sealed record ModelRouteBinding(string ProviderId, string Model, string Protocol, string Revision);

public interface IModelRouteResolver
{
    (ModelRouteBinding Binding, IModelProvider Provider) BindRoute(string model, ModelRouteBinding? binding,
        bool preferTools, bool requireUnambiguous = false);
}
public sealed record AgentEvent(string Type, string? Text = null)
{
    public string? StageId { get; init; }
    public Guid? RunId { get; init; }
    public ToolExecution? Execution { get; init; }
}

public interface IModelProvider
{
    ModelContextLimits? ContextLimits => null;

    Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta,
        CancellationToken cancellationToken);
}

public sealed record ModelUpdate(string? Text = null, ToolCall? Tool = null)
{
    public ModelUsage? Usage { get; init; }
    public string? ResponseModel { get; init; }
    public string? UpstreamId { get; init; }
    public string? FinishReason { get; init; }
}
public sealed record ToolCall(string Id, string Name, string Arguments)
{
    public string? ThoughtSignature { get; init; }
}

public sealed record ToolContinuation(int Round, int OriginalMessageCount, IReadOnlyList<AgentMessage> Context,
    IReadOnlyList<ToolExecution> Pending);

public enum AgentLoopEndReason
{
    Completed,
    ToolRoundLimit,
    ApprovalRequired,
    Cancelled,
    Failed,
    Interrupted,
    ContextLimit
}

public sealed record AgentLoopResult(AgentLoopEndReason Reason, string Output);

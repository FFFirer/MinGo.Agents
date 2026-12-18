namespace MinGo.Agents.Core;

public sealed record AgentMessage(string Role, string Text, ToolCall? Call = null)
{
    public IReadOnlyList<AgentAttachment> Attachments { get; init; } = [];
    public IReadOnlyList<ToolCall>? Calls { get; init; }
    /// <summary>Tool calls carried by this message, covering both the single-call and multi-call representations.</summary>
    public IReadOnlyList<ToolCall> ToolCalls => Calls ?? (Call is { } call ? [call] : []);
    public bool ToolError { get; init; }
    public string? ResultReference { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsResultPreview { get; init; }
    public bool PreserveInContext { get; init; }
    /// <summary>Exclude message text from context diagnostics while retaining it in the model request.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HideFromContextPreview { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public ModelResponseMetadata? ModelResponse { get; init; }
}
public sealed record ModelResponseMetadata(ModelUsage? Usage, string? ResponseModel, string? UpstreamId,
    string? FinishReason = null, double? FirstOutputMs = null);

public sealed record ModelRequest(Guid SessionId, string? SystemPrompt, IReadOnlyList<AgentMessage> Messages,
    IReadOnlyList<AgentToolDefinition> Tools)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<ModelResponseMetadata, CancellationToken, ValueTask>? ObserveResponse { get; init; }
    public string? ReasoningEffort { get; init; }
    public int? MaxOutputTokens { get; init; }
}

public sealed record AgentModel(string Id, string Provider, string Name)
{
    public IReadOnlyList<AgentModelProtocol> Protocols { get; init; } = [];
    public int? ContextWindow { get; init; }
    public int? MaxOutputTokens { get; init; }
    public string ContextSource { get; init; } = "application_default";
    public IReadOnlyList<string> ReasoningEfforts { get; init; } = [];
    public string? DefaultReasoningEffort { get; init; }
}
public sealed record AgentModelProtocol(string Id, IReadOnlyList<string> ReasoningEfforts, string? DefaultReasoningEffort,
    int? ContextWindow, int? MaxOutputTokens)
{
    public int? MaxInputTokens { get; init; }
    public IReadOnlyList<string> InputModalities { get; init; } = ["text"];
}
public interface IModelProvider
{
    IReadOnlyList<string> InputModalities => ["text"];
    ModelContextLimits? ContextLimits => null;
    /// <summary>Optional request features the provider supports; unsupported features degrade via <see cref="ModelProviderCapabilities.Adapt"/>.</summary>
    ModelProviderCapabilities Capabilities => ModelProviderCapabilities.Default;

    Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta,
        CancellationToken cancellationToken);
}

public sealed record ToolCall(string Id, string Name, string Arguments)
{
    /// <summary>Provider-private tool continuation, including signatures or chat reasoning. Excluded from public views.</summary>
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
    ContextLimit,
    ReconciliationRequired,
    InputRequired
}

public sealed record AgentLoopResult(AgentLoopEndReason Reason, string Output);

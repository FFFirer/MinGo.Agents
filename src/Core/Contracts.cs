namespace MinGo.Agents.Core;

public sealed record AgentMessage(string Role, string Text, ToolCall? Call = null)
{
    public IReadOnlyList<ToolCall>? Calls { get; init; }
    internal IReadOnlyList<ToolCall> ToolCalls => Calls ?? (Call is { } call ? [call] : []);
    public bool ToolError { get; init; }
}
public sealed record AgentModel(string Id, string Provider, string Name);
public sealed record AgentSession(Guid Id, string Title, string ModelId,
    DateTimeOffset UpdatedAt, IReadOnlyList<AgentMessage> Messages)
{
    public IReadOnlyList<AgentRun> Runs { get; init; } = [];
    public string? PresetId { get; init; }
    public Guid? WorkspaceId { get; init; }
}
public sealed record AgentEvent(string Type, string? Text = null)
{
    public Guid? RunId { get; init; }
    public ToolExecution? Execution { get; init; }
}

public interface IModelProvider
{
    string Id { get; }

    IAsyncEnumerable<ModelUpdate> GenerateAsync(string model,
        IReadOnlyList<AgentMessage> history, CancellationToken cancellationToken);

    IAsyncEnumerable<ModelUpdate> GenerateAsync(Guid sessionId, string model,
        IReadOnlyList<AgentMessage> history, CancellationToken cancellationToken) =>
        GenerateAsync(model, history, cancellationToken);

    IAsyncEnumerable<ModelUpdate> GenerateAsync(Guid sessionId, string model,
        IReadOnlyList<AgentMessage> history, IReadOnlyList<AgentToolDefinition> tools,
        CancellationToken cancellationToken) => GenerateAsync(sessionId, model, history, cancellationToken);
}

public sealed record ModelUpdate(string? Text = null, ToolCall? Tool = null)
{
    public ModelUsage? Usage { get; init; }
    public string? ResponseModel { get; init; }
    public string? UpstreamId { get; init; }
}
public sealed record ToolCall(string Id, string Name, string Arguments)
{
    public string? ThoughtSignature { get; init; }
}

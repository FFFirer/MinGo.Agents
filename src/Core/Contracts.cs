namespace MinGo.Agents.Core;

public sealed record AgentMessage(string Role, string Text, ToolCall? Call = null);
public sealed record AgentModel(string Id, string Provider, string Name);
public sealed record AgentSession(Guid Id, string Title, string ModelId,
    DateTimeOffset UpdatedAt, IReadOnlyList<AgentMessage> Messages);
public sealed record AgentEvent(string Type, string? Text = null);

public interface IModelProvider
{
    string Id { get; }

    IAsyncEnumerable<ModelUpdate> GenerateAsync(string model,
        IReadOnlyList<AgentMessage> history, CancellationToken cancellationToken);

    IAsyncEnumerable<ModelUpdate> GenerateAsync(Guid sessionId, string model,
        IReadOnlyList<AgentMessage> history, CancellationToken cancellationToken) =>
        GenerateAsync(model, history, cancellationToken);
}

public sealed record ModelUpdate(string? Text = null, ToolCall? Tool = null);
public sealed record ToolCall(string Id, string Name, string Arguments)
{
    public string? ThoughtSignature { get; init; }
}

using System.Text.Json;

namespace MinGo.Agents.Core;

public sealed record AgentToolDefinition(string Name, string Description, JsonElement Parameters);

public sealed record AgentTool(AgentToolDefinition Definition,
    Func<JsonElement, CancellationToken, ValueTask<string>> Execute)
{
    public static AgentTool UtcTime { get; } = new(
        new("utc_time", "Get the current UTC time.", JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new Dictionary<string, object>()
        })),
        (_, _) => ValueTask.FromResult(DateTimeOffset.UtcNow.ToString("O")));
}

public sealed record ToolExecution(int Round, ToolCall Call, string Status, string? Result = null)
{
    public Guid? SourceModelCallId { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
}

public sealed record AgentRun(Guid Id, string ModelId, string Input, DateTimeOffset StartedAt,
    string Status, IReadOnlyList<ToolExecution> Tools, string? Output = null, DateTimeOffset? EndedAt = null)
{
    public string? TaskId { get; init; }
    public string? TraceId { get; init; }
    public IReadOnlyList<ModelCall> ModelCalls { get; init; } = [];
    public int? AssistantMessageIndex { get; init; }
}

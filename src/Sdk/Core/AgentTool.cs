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
    public string? StageId { get; init; }
    public ToolExecution ForPublicView() => Call.ThoughtSignature is null ? this : this with { Call = Call with { ThoughtSignature = null } };
    public Guid? SourceModelCallId { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
}

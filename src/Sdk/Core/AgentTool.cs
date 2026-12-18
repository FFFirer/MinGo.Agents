using System.Text.Json;

namespace MinGo.Agents.Core;

public sealed record AgentToolDefinition(string Name, string Description, JsonElement Parameters);

public enum ToolKind
{
    Standard,
    AskUser,
    ResultReference
}

/// <summary>Loop semantics declared by a tool instead of inspecting delegates or tool names.</summary>
public sealed record ToolSemantics
{
    public static ToolSemantics Standard { get; } = new();
    public ToolKind Kind { get; init; } = ToolKind.Standard;
    /// <summary>AskUser: parses and validates pending call arguments into questions; null when invalid.</summary>
    public Func<string, UserInput?>? ParseQuestions { get; init; }
    /// <summary>AskUser: produces the tool result text from parsed questions and returned answers.</summary>
    public Func<UserInput, QuestionAnswer[], string>? AnswerQuestions { get; init; }
    /// <summary>AskUser: tool result reported when arguments fail validation.</summary>
    public string InvalidArgumentsResult { get; init; } = "Invalid questions. Check ids, types, options and selection limits.";
}

public sealed record AgentTool(AgentToolDefinition Definition,
    Func<JsonElement, CancellationToken, ValueTask<string>> Execute)
{
    /// <summary>Hosts increment this when replacing a tool implementation or captured execution configuration.</summary>
    public string Revision { get; init; } = "1";
    /// <summary>Execution semantics consumed by the loop; standard tools execute their delegate directly.</summary>
    public ToolSemantics Semantics { get; init; } = ToolSemantics.Standard;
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
    public bool Prepared { get; init; }
    public string? ArgumentsHash { get; init; }
    public string OperationId => $"{SourceModelCallId:N}:{Round}:{Call.Id}";
    public string? OriginalResult { get; init; }
    public bool OriginalIsError { get; init; }
    public string? ProjectionInput { get; init; }
    public Guid? ReconciliationId { get; init; }
    public ToolExecution ForPublicView() => this with
    {
        Call = Call with { ThoughtSignature = null }, OriginalResult = null, OriginalIsError = false, ProjectionInput = null,
        Result = Call.Name == "read_skill_resource" ? null : Result
    };
    public Guid? SourceModelCallId { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
}

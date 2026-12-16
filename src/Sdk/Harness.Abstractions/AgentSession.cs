using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

public sealed record AgentSession(Guid Id, string Title, string ModelId,
    DateTimeOffset UpdatedAt, IReadOnlyList<AgentMessage> Messages)
{
    public long Revision { get; init; }
    public RemoteAgentBinding? Remote { get; init; }
    public SessionContextSummary? ContextSummary { get; init; }
    public bool AutoCompressContext { get; init; } = true;
    public IReadOnlyList<ContextOperation> ContextOperations { get; init; } = [];
    public IReadOnlyList<AgentRun> Runs { get; init; } = [];
    public required HarnessDefinition Plan { get; init; }
    public required string HarnessId { get; init; }
    public string? ReasoningEffort { get; init; }
    public ModelContextLimits? ContextLimits { get; init; }
    public Guid? WorkspaceId { get; init; }
    public ModelRouteBinding? Route { get; init; }
    public IReadOnlyDictionary<string, SessionModelPreference> ModelPreferences { get; init; } = new Dictionary<string, SessionModelPreference>();

    /// <summary>Includes failed compression preflights whose ordinary run was never started.</summary>
    public bool HasTurnExecution(Guid executionId) => Runs.Any(run => run.TurnExecutionId == executionId) ||
        ContextOperations.Any(operation => operation.TurnExecutionId == executionId);

    /// <summary>The store and SDK queries are trusted; use this projection for application responses.</summary>
    public AgentSession ForPublicView() => this with
    {
        Plan = Plan with { Profile = Plan.Profile is { } binding ? binding with { Components = [], Resources = [] } : null },
        Messages = Messages.Select(m => m with { Attachments = m.Attachments.Select(a => a with { Data = "" }).ToArray() }).ToArray(),
        Runs = Runs.Select(run => run.ForPublicView()).ToArray()
    };
}

public sealed record SessionModelPreference(string? ReasoningEffort, ModelContextLimits? ContextLimits, ModelRouteBinding? Route);

public sealed record SessionContextSummary(string Text, int MessageCount, DateTimeOffset CreatedAt);
public sealed record SessionContextSnapshot(DateTimeOffset CreatedAt, long Revision, ContextProjection Projection, SessionContextSummary? Summary, bool CanCompress)
{
    public bool AutoCompress { get; init; } = true;
    public bool CanConfigure { get; init; } = true;
    public ContextOperation? LastOperation { get; init; }
    public IReadOnlyList<ContextOperation> Operations { get; init; } = [];
}

public sealed record ContextOperation(Guid Id, string Reason, string Status, DateTimeOffset StartedAt,
    DateTimeOffset EndedAt, long BeforeTokens, long AfterTokens, IReadOnlyList<ModelCall> Calls,
    string? ErrorCode = null)
{
    public SessionContextSummary? Summary { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? TurnExecutionId { get; init; }
}

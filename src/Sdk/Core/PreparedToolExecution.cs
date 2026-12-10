namespace MinGo.Agents.Core;

/// <summary>A prepared invocation has frozen arguments; executing it is separate from granting permission.</summary>
public sealed class PreparedToolExecution(ToolExecution execution, bool requiresApproval, bool denied,
    Func<CancellationToken, Task<ToolExecution>> execute, Func<ValueTask>? release = null) : IAsyncDisposable
{
    public ToolExecution Execution { get; } = execution;
    public bool RequiresApproval { get; } = requiresApproval;
    public bool Denied { get; } = denied;
    public Task<ToolExecution> ExecuteAsync(CancellationToken ct) => execute(ct);
    public ValueTask DisposeAsync() => release?.Invoke() ?? ValueTask.CompletedTask;
}

public delegate Task<PreparedToolExecution> PrepareToolExecution(ToolExecution execution, AgentTool tool, bool? approved,
    Func<ToolExecution, CancellationToken, Task> checkpoint, CancellationToken ct);

/// <summary>A tool may report a lost response after a possible side effect; this is not a retryable failure.</summary>
public sealed class ToolOutcomeUnknownException() : AgentExecutionException("tool_outcome_unknown");

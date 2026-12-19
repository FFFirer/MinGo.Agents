using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

/// <summary>Interrupted-run classification and read-time recovery projection.
/// <para><see cref="RecoverInterrupted"/> is a pure derivation over a persisted run: it never writes to storage.
/// Session reads (<c>AgentRuntime.GetAsync</c>/<c>ListAsync</c> via <c>AgentSessionDirectory</c>) apply it to in-memory
/// copies only. The returned paused/interrupted/needs_reconciliation states, tool unknowns and derived revisions are
/// derived state that is not persisted ("派生状态、不持久"); the stored snapshot keeps its original status and revision
/// until a mutating operation (resume, decision, reconciliation, cancellation or execution cleanup) commits. Derived
/// revision values are deterministic for a given persisted run and are what resume/decision/reconciliation calls
/// validate against after applying the same projection. Remote runs and runs executing in this process are returned
/// unchanged. For a crashed run without a continuation, the projected <c>interrupted</c> <c>EndedAt</c> is the
/// observation time of the read, not a durable crash timestamp.</para></summary>
public static class RunRecovery
{
    public static bool IsBlocking(AgentRun run) => RecoverInterrupted(run).Status is
        "paused" or "waiting_for_human" or "needs_reconciliation";

    /// <summary>Derived read-time recovery projection for a persisted run. Returns the effective status, tool states
    /// and revision without modifying storage; idempotent on its own output. Callers persist the result only when they
    /// commit a mutation.</summary>
    public static AgentRun RecoverInterrupted(AgentRun run)
    {
        // A remote run is owned by the remote agent. Local process loss cannot infer its outcome.
        if (run.Remote is not null) return run;
        if (run.Status != "running") return RequireReconciliation(run);
        if (run.Continuation is { } progress)
        {
            static ToolExecution PreservePending(ToolExecution tool) =>
                tool.Status == "running" ? tool with { Status = "unknown" } : tool;

            return RequireReconciliation(run with
            {
                Status = "paused", PauseReason = "interrupted", Revision = checked(run.Revision + 1),
                Continuation = progress with { Pending = progress.Pending.Select(PreservePending).ToArray() },
                Tools = run.Tools.Select(PreservePending).ToArray(),
                Stages = run.Stages.Select(stage => stage.Status == "running"
                    ? stage with { Status = "paused" } : stage).ToArray()
            });
        }
        var ended = DateTimeOffset.UtcNow;
        return RequireReconciliation(run with
        {
            Status = "interrupted", EndedAt = ended,
            Tools = run.Tools.Select(MarkUnfinished).ToArray(),
            Stages = run.Stages.Select(stage => stage.Status == "running"
                ? stage with { Status = "interrupted", EndedAt = ended } : stage).ToArray()
        });
    }

    private static AgentRun RequireReconciliation(AgentRun run)
    {
        if (run.Status is "needs_reconciliation" or "completed" or "failed" or "cancelled" || !run.Tools.Any(tool => tool.Status == "unknown") &&
            run.Continuation?.Pending.Any(tool => tool.Status == "unknown") != true) return run;
        return run with
        {
            Status = "needs_reconciliation", PauseReason = "unknown_tool_result", Revision = checked(run.Revision + 1),
            Stages = run.Stages.Select(stage => stage.Status is "running" or "paused"
                ? stage with { Status = "needs_reconciliation" } : stage).ToArray()
        };
    }

    public static ToolExecution MarkUnfinished(ToolExecution execution) => execution.Status switch
    {
        "running" => execution with { Status = "unknown" },
        "pending" => execution with { Status = "skipped" },
        _ => execution
    };

}

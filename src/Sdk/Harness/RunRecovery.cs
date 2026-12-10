using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

public static class RunRecovery
{
    public static bool IsBlocking(AgentRun run) => RecoverInterrupted(run).Status is
        "paused" or "waiting_for_human" or "needs_reconciliation";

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

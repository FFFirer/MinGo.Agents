using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

internal static class RunRecovery
{
    public static AgentRun RecoverInterrupted(AgentRun run)
    {
        if (run.Status != "running") return run;
        if (run.Continuation is { } progress)
        {
            static ToolExecution PreservePending(ToolExecution tool) =>
                tool.Status == "running" ? tool with { Status = "unknown" } : tool;

            return run with
            {
                Status = "paused", PauseReason = "interrupted", Revision = checked(run.Revision + 1),
                Continuation = progress with { Pending = progress.Pending.Select(PreservePending).ToArray() },
                Tools = run.Tools.Select(PreservePending).ToArray(),
                Stages = run.Stages.Select(stage => stage.Status == "running"
                    ? stage with { Status = "paused" } : stage).ToArray()
            };
        }
        var ended = DateTimeOffset.UtcNow;
        return run with
        {
            Status = "interrupted", EndedAt = ended,
            Tools = run.Tools.Select(MarkUnfinished).ToArray(),
            Stages = run.Stages.Select(stage => stage.Status == "running"
                ? stage with { Status = "interrupted", EndedAt = ended } : stage).ToArray()
        };
    }

    public static ToolExecution MarkUnfinished(ToolExecution execution) => execution.Status switch
    {
        "running" => execution with { Status = "unknown" },
        "pending" => execution with { Status = "skipped" },
        _ => execution
    };

}

namespace MinGo.Agents.Harness;

internal static class SessionRecovery
{
    public static bool HasUnfinishedRuns(AgentSession session) =>
        session.Runs.Any(run => run.Status == "running");

    public static AgentSession Reconcile(AgentSession session, DateTimeOffset recoveredAt) =>
        session with
        {
            Runs = session.Runs.Select(run => run.Status == "running" ? run with
            {
                Status = "interrupted",
                EndedAt = recoveredAt,
                ModelCalls = run.ModelCalls.Select(call => call.Status == "running"
                    ? call with { Status = "interrupted", EndedAt = recoveredAt } : call).ToArray(),
                Stages = run.Stages.Select(stage => stage.Status == "running"
                    ? stage with { Status = "interrupted", EndedAt = recoveredAt } : stage).ToArray(),
                Tools = run.Tools.Select(tool => tool.Status switch
                {
                    "running" => tool with { Status = "unknown", EndedAt = recoveredAt },
                    "pending" => tool with { Status = "skipped", EndedAt = recoveredAt },
                    _ => tool
                }).ToArray()
            } : run).ToArray()
        };
}

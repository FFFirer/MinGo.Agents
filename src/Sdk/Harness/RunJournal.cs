using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

/// <summary>Owns run persistence: revision tracking, interaction receipts and staged call stamping.</summary>
internal sealed class RunJournal(ISessionStore store, HarnessOptions options, RunState state)
{
    public ModelCall StampCall(ModelCall call) => PriceCall(call with { StageId = state.CurrentStageId });

    public ToolExecution StampTool(ToolExecution tool) => tool with { StageId = state.CurrentStageId };

    public async Task SaveRunAsync(AgentSession snapshot, AgentRun updatedRun, CancellationToken token)
    {
        if (state.Accepted is { } accepted)
        {
            var consumed = updatedRun.Continuation?.Pending.FirstOrDefault()?.OperationId != accepted.OperationId ||
                updatedRun.Status == "waiting_for_human";
            updatedRun = updatedRun with
            {
                Interactions = updatedRun.Interactions.Select(i =>
                    i.Id == accepted.Id ? i with { Receipt = i.Receipt! with { ResumeStatus = consumed ? "consumed" : "started" } } : i).ToArray()
            };
        }
        var committed = await store.CommitAsync(snapshot with
        {
            Runs = snapshot.Runs.Any(item => item.Id == updatedRun.Id)
                ? snapshot.Runs.Select(item => item.Id == updatedRun.Id ? updatedRun : item).ToArray()
                : [.. snapshot.Runs, updatedRun],
            UpdatedAt = DateTimeOffset.UtcNow
        }, state.CommittedRevision ?? snapshot.Revision, token);
        state.CommittedRevision = committed.Revision;
        state.TraceStatus = updatedRun.Status;
    }

    public Task SaveProgressAsync(CancellationToken token, AgentLoopSnapshot? snapshot = null)
    {
        snapshot ??= state.Loop?.Snapshot;
        return SaveRunAsync(state.Session!, state.Run! with
        {
            Continuation = snapshot?.Progress, StageIndex = state.StageIndex, StageOutputs = state.StageOutputs.ToArray(),
            Stages = state.Stages.ToArray(), ModelCalls = [.. state.ModelCalls, .. (snapshot?.ModelCalls ?? []).Select(StampCall)],
            Tools = [.. state.Executions, .. (snapshot?.Tools ?? []).Select(StampTool)]
        }, token);
    }

    private ModelCall PriceCall(ModelCall call) => call.EndedAt is null || call.Status == "context_limit" || options.Price is null
        ? call : call with { Cost = options.Price(call) };
}

using System.Security.Cryptography;
using System.Text;
using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

public static class ModelCallLedger
{
    public static IEnumerable<ModelCallEntry> FromSnapshots(IEnumerable<AgentSession> sessions)
    {
        foreach (var session in sessions)
        {
            foreach (var run in session.Runs)
                foreach (var (call, index) in run.ModelCalls.Select((call, index) => (call, index)))
                    yield return Entry(call, run.Id, null, index);
            foreach (var operation in session.ContextOperations)
                foreach (var (call, index) in operation.Calls.Select((call, index) => (call, index)))
                    yield return Entry(call, null, operation.Id, index);

            ModelCallEntry Entry(ModelCall call, Guid? run, Guid? operation, int index)
            {
                if (call.Id == Guid.Empty)
                    call = call with { Id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{session.Id}/{run}/{operation}/{index}"))[..16]) };
                return ModelCallUpdates.WithoutContent(new(session.Id, run, operation, session.HarnessId, call, 0, call.EndedAt ?? call.StartedAt));
            }
        }
    }

    /// <summary>Restartable import; existing ledger evidence always wins over snapshots.</summary>
    public static async Task ImportAsync(IModelCallStore ledger, IEnumerable<AgentSession> sessions, CancellationToken ct = default)
    {
        foreach (var entry in FromSnapshots(sessions)) await ledger.UpsertAsync(entry, ct);
    }

    /// <summary>Call once at exclusive host startup, before admitting work, never from a live query.</summary>
    public static async Task RecoverAsync(IModelCallStore ledger, CancellationToken ct = default)
    {
        foreach (var entry in await ledger.ListAsync(ct: ct))
            if (entry.Call.Status == "running" && entry.Call.Purpose != "remote")
                await ledger.UpsertAsync(entry with
                {
                    Revision = checked(entry.Revision + 1),
                    Call = entry.Call with { Status = "interrupted", EndedAt = entry.ObservedAt }
                }, ct);
    }
}

internal sealed class ModelCallRecorder(HarnessOptions options, Guid sessionId, Guid? runId,
    Guid? contextOperationId, string harnessId, string? stageId = null)
{
    private readonly Dictionary<Guid, long> revisions = [];
    private readonly SemaphoreSlim gate = new(1);
    public async Task RecordAsync(ModelCall call, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            call = call with { StageId = stageId ?? call.StageId };
            if (options.Price is not null && call.Usage is not null && call.Cost is null)
                call = call with { Cost = options.Price(call) };
            var revision = revisions.GetValueOrDefault(call.Id) + 1;
            revisions[call.Id] = revision;
            await options.ModelCalls!.UpsertAsync(ModelCallUpdates.WithoutContent(new(sessionId, runId, contextOperationId, harnessId,
                call, revision, DateTimeOffset.UtcNow)), ct);
        }
        catch (Exception error) when (error is not ModelCallPersistenceException)
        {
            AgentDiagnostics.RecordLedgerError(sessionId, runId, call.Id, contextOperationId);
            try { options.PolicyDiagnostic?.Invoke("model_call_ledger_write"); } catch { }
            throw new ModelCallPersistenceException(error);
        }
        finally { gate.Release(); }
    }
}

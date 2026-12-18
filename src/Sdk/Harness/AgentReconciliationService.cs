using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

/// <summary>Recovery inspection and operator reconciliation for unknown tool results.</summary>
internal sealed class AgentReconciliationService(AgentRuntime runtime)
{
    public async Task<RunRecoveryInfo?> GetRecoveryAsync(Guid sessionId, Guid runId, CancellationToken ct = default)
    {
        var session = await runtime.GetAsync(sessionId, ct);
        var run = session?.Runs.FirstOrDefault(item => item.Id == runId);
        if (run is null) return null;
        var pending = run.Continuation?.Pending ?? [];
        var unknown = run.Tools.Concat(pending).Where(tool => tool.Status == "unknown")
            .DistinctBy(tool => tool.OperationId).Select(tool =>
            {
                var supported = pending.Any(item => item.OperationId == tool.OperationId) && HasFrozenIntent(tool) &&
                    run.CompositionHash is not null;
                return new ReconciliationOperation(tool.ForPublicView(), supported,
                    supported ? null : "此记录缺少可恢复检查点或冻结参数；请保留外部核对记录并另开会话。");
            }).ToArray();
        var busy = runtime.IsRunning(sessionId);
        var compatible = session!.Plan.Profile is null || runtime.ProfileRuntimes.ContainsKey(session.Plan.Profile.ExecutionId);
        return new(run.Id, run.Revision, run.Status, unknown.Length > 0,
            !busy && compatible && run.Status == "needs_reconciliation" && unknown.Any(item => item.CanReconcile),
            !busy && compatible && run.Status == "paused" && run.Continuation is not null && unknown.Length == 0 && run.CompositionHash is not null,
            Array.AsReadOnly(unknown));
    }

    /// <summary>Records an operator decision atomically; never invokes a model, middleware or tool.</summary>
    public async Task<AgentSession> ReconcileAsync(Guid sessionId, Guid runId, ReconciliationDecision decision, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(decision);
        if (decision.Id == Guid.Empty || decision.Revision <= 0 || string.IsNullOrWhiteSpace(decision.OperationId) ||
            string.IsNullOrWhiteSpace(decision.ArgumentsHash) || string.IsNullOrWhiteSpace(decision.Evidence) ||
            decision.Evidence.Length > 16000 || decision.Applied && (string.IsNullOrWhiteSpace(decision.Result) || decision.Result.Length > 128000) ||
            !decision.Applied && decision.Result is not null)
            throw new ArgumentException("A reconciliation requires an operation, digest, revision, verified evidence and an applied result.");
        decision = decision with { Evidence = decision.Evidence.Trim() };
        using var operation = runtime.Operations.Enter(sessionId);
        var session = await runtime.Store.GetAsync(sessionId, ct) ?? throw new KeyNotFoundException();
        _ = runtime.ForPlan(session.Plan);
        session = session with { Runs = session.Runs.Select(RunRecovery.RecoverInterrupted).ToArray() };
        var run = session.Runs.FirstOrDefault(item => item.Id == runId) ?? throw new KeyNotFoundException();
        var recorded = run.Reconciliations.FirstOrDefault(item => item.Decision.Id == decision.Id);
        if (recorded is not null)
        {
            if (recorded.Decision != decision) throw new ReconciliationConflictException();
            return session;
        }
        if (run.Status != "needs_reconciliation" || run.Revision != decision.Revision || run.CompositionHash is null || run.Continuation is null)
            throw new ReconciliationConflictException();
        var tool = run.Continuation.Pending.FirstOrDefault(item => item.OperationId == decision.OperationId);
        if (tool is null || tool.Status != "unknown" || !HasFrozenIntent(tool) || tool.ArgumentsHash != decision.ArgumentsHash)
            throw new ReconciliationConflictException();
        var replacement = tool with
        {
            Status = decision.Applied ? "projecting" : "not_applied", ReconciliationId = decision.Id,
            OriginalResult = decision.Applied ? decision.Result : null, OriginalIsError = false,
            ProjectionInput = decision.Applied ? decision.Result : null,
            Result = decision.Applied ? null : "Human verification confirmed that this operation did not take effect. Do not replay it; a new operation requires authorization.",
            EndedAt = DateTimeOffset.UtcNow
        };
        var continuation = run.Continuation with
        {
            Pending = run.Continuation.Pending.Select(item => item.OperationId == tool.OperationId ? replacement : item).ToArray()
        };
        var unresolved = continuation.Pending.Any(item => item.Status == "unknown");
        var updated = run with
        {
            Revision = checked(run.Revision + 1), Status = unresolved ? "needs_reconciliation" : "paused",
            PauseReason = unresolved ? "unknown_tool_result" : "reconciled", FailureCode = null,
            Continuation = continuation,
            Tools = run.Tools.Select(item => item.OperationId == tool.OperationId ? replacement : item).ToArray(),
            Reconciliations = [.. run.Reconciliations, new(decision, tool, DateTimeOffset.UtcNow)],
            Stages = run.Stages.Select(stage => stage.Status == "needs_reconciliation"
                ? stage with { Status = unresolved ? "needs_reconciliation" : "paused" } : stage).ToArray()
        };
        try
        {
            return await runtime.Store.CommitAsync(session with
            {
                Runs = session.Runs.Select(item => item.Id == runId ? updated : item).ToArray(), UpdatedAt = DateTimeOffset.UtcNow
            }, session.Revision, ct);
        }
        catch (SessionRevisionConflictException)
        {
            var current = await runtime.Store.GetAsync(sessionId, ct);
            if (current?.Runs.FirstOrDefault(item => item.Id == runId)?.Reconciliations
                .Any(item => item.Decision == decision) == true) return current;
            throw new ReconciliationConflictException();
        }
    }

    private static bool HasFrozenIntent(ToolExecution tool)
    {
        if (!tool.Prepared || tool.ArgumentsHash is null) return false;
        try { return ToolArguments.Hash(tool.Call.Arguments) == tool.ArgumentsHash; }
        catch (Exception error) when (error is ArgumentException or System.Text.Json.JsonException) { return false; }
    }
}

public sealed class ReconciliationConflictException : Exception;

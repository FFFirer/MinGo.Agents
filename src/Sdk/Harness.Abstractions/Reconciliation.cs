using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

public sealed record ReconciliationDecision(Guid Id, int Revision, string OperationId, string ArgumentsHash,
    bool Applied, string Evidence, string? Result = null);

public sealed record ToolReconciliation(ReconciliationDecision Decision, ToolExecution Original, DateTimeOffset RecordedAt)
{
    public ToolReconciliation ForPublicView() => this with
    {
        Decision = Decision with { Result = null }, Original = Original.ForPublicView() with { Result = null }
    };
}

public sealed record ReconciliationOperation(ToolExecution Tool, bool CanReconcile, string? UnavailableReason);
public sealed record RunRecoveryInfo(Guid RunId, int Revision, string Status, bool RequiresReconciliation,
    bool CanReconcile, bool CanContinue, IReadOnlyList<ReconciliationOperation> UnknownOperations);

using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

internal enum RunLoopOutcome
{
    Continue,
    PausedForBudget,
    QuestionRequired,
    ApprovalRequired,
    NeedsReconciliation,
    ContextLimit
}

internal sealed record PauseTransition(HumanInteraction? Interaction, string Status, Guid? ApprovalId,
    string? PauseReason, ToolContinuation? Continuation);

/// <summary>Pure mapping from loop events and cleanup conditions to durable run states.</summary>
internal static class RunStatusTransitions
{
    internal static RunLoopOutcome OutcomeFor(string eventType) => eventType switch
    {
        "run_paused" => RunLoopOutcome.PausedForBudget,
        "interaction_required" => RunLoopOutcome.QuestionRequired,
        "approval_required" => RunLoopOutcome.ApprovalRequired,
        "reconciliation_required" => RunLoopOutcome.NeedsReconciliation,
        "context_limit" => RunLoopOutcome.ContextLimit,
        _ => RunLoopOutcome.Continue
    };

    internal static PauseTransition? ForPause(AgentRun run, AgentLoopSnapshot snapshot, string eventType,
        Guid interactionId, DateTimeOffset now, UserInput? question = null)
    {
        var budgetPaused = eventType == "run_paused";
        var waiting = budgetPaused ? snapshot.Progress : snapshot.Continuation;
        if (waiting is null) return null;
        if (budgetPaused) return new(null, "paused", null, "tool_budget", waiting);
        var asking = eventType == "interaction_required";
        if (asking && question is not { Questions: { Length: > 0 } })
            throw new ArgumentException("Question interactions require parsed, non-empty questions.", nameof(question));
        var tool = waiting.Pending[0];
        var interaction = new HumanInteraction(interactionId, asking ? "question" : "approval",
            checked(run.Revision + 1), tool.OperationId, tool.ArgumentsHash, tool.Call.Name, now,
            asking ? question : null);
        return new(interaction, "waiting_for_human", asking ? null : interactionId, null, waiting);
    }

    internal static string? FailureCodeForContextLimit(bool hasSkill) => hasSkill ? "skill_context_limit" : (string?)null;

    internal static string CleanupStatus(bool cancelled, ToolContinuation? progress) =>
        progress is null ? cancelled ? "cancelled" : "interrupted" : "running";
}

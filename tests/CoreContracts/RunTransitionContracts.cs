using MinGo.Agents.Core;
using MinGo.Agents.Harness;

internal static class RunTransitionContracts
{
    public static void Verify()
    {
        // Loop events map to durable run outcomes.
        Check(RunStatusTransitions.OutcomeFor("run_paused") == RunLoopOutcome.PausedForBudget, "run_paused outcome");
        Check(RunStatusTransitions.OutcomeFor("interaction_required") == RunLoopOutcome.QuestionRequired, "interaction outcome");
        Check(RunStatusTransitions.OutcomeFor("approval_required") == RunLoopOutcome.ApprovalRequired, "approval outcome");
        Check(RunStatusTransitions.OutcomeFor("reconciliation_required") == RunLoopOutcome.NeedsReconciliation, "reconciliation outcome");
        Check(RunStatusTransitions.OutcomeFor("context_limit") == RunLoopOutcome.ContextLimit, "context_limit outcome");
        foreach (var other in new[] { "delta", "tool", "tool_start", "steering_applied", "stage_start", "no_progress" })
            Check(RunStatusTransitions.OutcomeFor(other) == RunLoopOutcome.Continue, $"unexpected outcome for {other}");

        var started = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var now = DateTimeOffset.Parse("2026-01-01T00:01:00Z");
        var run = new AgentRun(Guid.NewGuid(), "model", "prompt", started, "running", []) { Revision = 2 };
        var editing = new ToolCall("call-1", "workspace_edit", "{\"path\":\"a\"}");
        var waiting = new ToolContinuation(1, 0, [], [new ToolExecution(1, editing, "pending") { ArgumentsHash = "hash" }]);

        // Budget pause: paused/tool_budget without a human interaction.
        var budgetSnapshot = new AgentLoopSnapshot("", [], [], [], waiting, null, null);
        var budget = RunStatusTransitions.ForPause(run, budgetSnapshot, "run_paused", Guid.NewGuid(), now);
        Check(budget is { Status: "paused", PauseReason: "tool_budget", ApprovalId: null, Interaction: null } &&
            budget.Continuation == waiting, "Budget pause transition");
        Check(RunStatusTransitions.ForPause(run, budgetSnapshot, "interaction_required", Guid.NewGuid(), now) is null,
            "Question without continuation must not pause");

        // Approval pause: waiting_for_human with a new approval interaction.
        var approvalId = Guid.NewGuid();
        var approvalSnapshot = new AgentLoopSnapshot("", [], [], [], null, waiting, null);
        var approval = RunStatusTransitions.ForPause(run, approvalSnapshot, "approval_required", approvalId, now);
        Check(approval is { Status: "waiting_for_human", ApprovalId: not null } &&
            approval.ApprovalId == approvalId && approval.PauseReason is null && approval.Continuation == waiting &&
            approval.Interaction is { Kind: "approval", Revision: 3, ToolName: "workspace_edit", Question: null } &&
            approval.Interaction.Id == approvalId, "Approval pause transition");

        // Structured question: waiting_for_human without approval id, with parsed questions.
        var asking = new ToolCall("call-2", UserInput.Name, """{"questions":[{"id":"scope","prompt":"Which scope?","type":"text"}]}""");
        var questionContinuation = waiting with { Pending = [new ToolExecution(1, asking, "pending") { ArgumentsHash = "hash" }] };
        var questionSnapshot = new AgentLoopSnapshot("", [], [], [], null, questionContinuation, null);
        var questionId = Guid.NewGuid();
        var question = RunStatusTransitions.ForPause(run with { Revision = 1 }, questionSnapshot, "interaction_required", questionId, now,
            new UserInput([new Question("scope", "Which scope?", "text")]));
        Check(question is { Status: "waiting_for_human", ApprovalId: null, PauseReason: null } &&
            question.Interaction is { Kind: "question", Revision: 2 } &&
            question.Interaction.Question is { Questions: [{ Id: "scope", Type: "text" }] } &&
            question.Interaction.Id == questionId, "Question pause transition");

        // Ordinary events with no pending continuation do not pause.
        Check(RunStatusTransitions.ForPause(run, budgetSnapshot, "delta", Guid.NewGuid(), now) is null, "Delta event must not pause");

        // Context-limit failure codes and cleanup transitions.
        Check(RunStatusTransitions.FailureCodeForContextLimit(true) == "skill_context_limit", "Skill context failure code");
        Check(RunStatusTransitions.FailureCodeForContextLimit(false) is null, "Plain context failure code");
        Check(RunStatusTransitions.CleanupStatus(false, null) == "interrupted", "Cleanup interrupted status");
        Check(RunStatusTransitions.CleanupStatus(true, null) == "cancelled", "Cleanup cancelled status");
        Check(RunStatusTransitions.CleanupStatus(false, waiting) == "running", "Cleanup with progress keeps running");
        Check(RunStatusTransitions.CleanupStatus(true, waiting) == "running", "Cancelled with progress keeps running");
        Console.WriteLine("Run transitions: loop outcomes, pause transitions, context-limit and cleanup statuses passed.");
    }

    private static void Check(bool condition, string message) { Xunit.Assert.True(condition, message); }
}

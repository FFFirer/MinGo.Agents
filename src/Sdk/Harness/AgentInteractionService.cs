using System.Text.Json;
using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

/// <summary>Interaction responses, interaction cancellation and paused skill cancellation.</summary>
internal sealed class AgentInteractionService(AgentRuntime runtime)
{
    // A receipt is independent of the lifetime of the HTTP request and the execution stream.
    public async Task<(InteractionReceipt Receipt, bool Replay)> AcceptInteractionAsync(Guid sessionId, Guid runId,
        Guid interactionId, InteractionSubmission response, CancellationToken ct = default)
    {
        if (response.SubmissionId == Guid.Empty || response.ExecutionId == Guid.Empty ||
            response.ExpectedInteractionRevision < 1 || response.Reason?.Length > 2000) throw new ArgumentException();
        // Freeze caller-owned arrays before the first await.
        response = response with { Answers = response.Answers?.Select(a => a is null ? throw new ArgumentException() :
            a with { SelectedOptionIds = a.SelectedOptionIds?.ToArray() }).ToArray() };
        if (JsonSerializer.SerializeToUtf8Bytes(response, new JsonSerializerOptions
            { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).Length > 32768)
            throw new ArgumentException("Interaction response too large.");
        async Task<(AgentSession, AgentRun, HumanInteraction)> Read()
        {
            var session = await runtime.Store.GetAsync(sessionId, ct) ?? throw new KeyNotFoundException();
            AgentRuntime.RequireLocal(session);
            var run = session.Runs.FirstOrDefault(r => r.Id == runId) ?? throw new KeyNotFoundException();
            run = run.WithLegacyApproval();
            var item = run.Interactions.FirstOrDefault(i => i.Id == interactionId) ?? throw new KeyNotFoundException();
            return (session, run, item);
        }
        var (session, run, item) = await Read();
        var content = response.Kind switch
        {
            "answer" when item.Question is not null && response.Answers is not null && response.Reason is null =>
                item.Question.Result(response.Answers),
            "approve" or "reject" when item.Kind == "approval" && response.Answers is null => response.Reason?.Trim(),
            _ => throw new ArgumentException()
        };
        var hash = ToolArguments.Hash(JsonSerializer.Serialize(new { version = 1, response.Kind,
            response.ExpectedInteractionRevision, content }));
        InteractionReceipt? Replay()
        {
            var prior = run.Interactions.FirstOrDefault(i => i.Receipt?.SubmissionId == response.SubmissionId);
            if (prior is null) return null;
            if (prior.Id != interactionId || prior.PayloadHash != hash) throw new ApprovalConflictException();
            return prior.Receipt;
        }
        if (Replay() is { } existing) return (existing, true);
        using var lease = runtime.Operations.Enter(sessionId);
        (session, run, item) = await Read();
        if (Replay() is { } saved) return (saved, true);
        if (run.Status != "waiting_for_human" || item.Status != "pending" ||
            item.Revision != response.ExpectedInteractionRevision || item.Revision != run.Revision ||
            run.Continuation?.Pending.FirstOrDefault() is not { } pending ||
            item.OperationId != pending.OperationId || item.ArgumentsHash != pending.ArgumentsHash ||
            pending.ArgumentsHash != ToolArguments.Hash(pending.Call.Arguments)) throw new ApprovalConflictException();
        var now = DateTimeOffset.UtcNow;
        var revision = checked(run.Revision + 1);
        var receipt = new InteractionReceipt(response.SubmissionId, item.Id, run.Id, revision,
            response.ExecutionId ?? Guid.NewGuid(), now, "accepted");
        var resolved = item with { Receipt = receipt, Response = response, PayloadHash = hash, Status = "resolved" };
        var updated = run with
        {
            ApprovalId = null, Status = "paused", PauseReason = "interaction_accepted", Revision = revision,
            Interactions = run.Interactions.Select(i => i.Id == item.Id ? resolved : i).ToArray()
        };
        await runtime.Store.CommitAsync(session with { UpdatedAt = now,
            Runs = session.Runs.Select(r => r.Id == runId ? updated : r).ToArray() }, session.Revision, ct);
        return (receipt, false);
    }

    public Task CancelInteractionAsync(Guid sessionId, Guid runId, Guid interactionId, int revision,
        CancellationToken ct = default) => CancelAsync(sessionId, runId, interactionId, revision, ct);

    /// <summary>Revoke a paused skill run without authorizing another tool or model call.
    /// Waiting interactions use CancelInteractionAsync. Unknown effects still require reconciliation.</summary>
    public Task CancelPausedSkillAsync(Guid sessionId, Guid runId, int revision, CancellationToken ct = default) =>
        CancelAsync(sessionId, runId, null, revision, ct);

    private async Task CancelAsync(Guid sessionId, Guid runId, Guid? interactionId, int revision, CancellationToken ct)
    {
        using var lease = runtime.Operations.Enter(sessionId);
        var session = await runtime.Store.GetAsync(sessionId, ct) ?? throw new KeyNotFoundException();
        AgentRuntime.RequireLocal(session);
        var run = session.Runs.FirstOrDefault(r => r.Id == runId) ?? throw new KeyNotFoundException();
        if (interactionId is not null)
        {
            run = run.WithLegacyApproval();
            if (run.Status != "waiting_for_human" ||
                !run.Interactions.Any(i => i.Id == interactionId && i.Status == "pending")) throw new ApprovalConflictException();
        }
        else
        {
            run = RunRecovery.RecoverInterrupted(run);
            if (run is not { Status: "paused", SkillSnapshot: not null, Continuation: not null } ||
                run.Tools.Concat(run.Continuation.Pending).Any(tool => tool.Status is "running" or "unknown" or "projecting"))
                throw new ApprovalConflictException();
        }
        if (run.Revision != revision) throw new ApprovalConflictException();
        var now = DateTimeOffset.UtcNow;
        var cancelled = run with
        {
            Status = "cancelled", Revision = checked(revision + 1), EndedAt = now, Continuation = null, ApprovalId = null, PauseReason = null,
            Tools = run.Tools.Select(RunRecovery.MarkUnfinished).ToArray(),
            Stages = run.Stages.Select(s => s.Status is "waiting_for_human" or "paused" ? s with { Status = "cancelled", EndedAt = now } : s).ToArray(),
            Interactions = run.Interactions.Select(i => i.Id == interactionId ? i with { Status = "cancelled" } : i).ToArray()
        };
        await runtime.Store.CommitAsync(session with { UpdatedAt = now,
            Runs = session.Runs.Select(r => r.Id == runId ? cancelled : r).ToArray() }, session.Revision, ct);
    }
}

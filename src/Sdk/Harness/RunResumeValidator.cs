using MinGo.Agents.Core;
using static MinGo.Agents.Harness.RunRecovery;

namespace MinGo.Agents.Harness;

internal sealed record ResumePlan(AgentRun? Previous, HumanInteraction? Accepted, ApprovalDecision? Decision,
    AgentEvent? TerminalEvent);

/// <summary>Recovery and decision validation, composition identity and frozen tool checks.</summary>
internal sealed class RunResumeValidator(HarnessOptions options)
{
    public static async Task<AgentSession> LoadSessionAsync(ISessionStore store, HarnessRunRequest request, CancellationToken ct)
    {
        var session = await store.GetAsync(request.SessionId, ct) ?? throw new KeyNotFoundException();
        if (session.Remote is not null) throw new RemoteSessionOperationException();
        if (request.TurnExecutionId is { } executionId && session.HasTurnExecution(executionId))
            throw new DuplicateTurnException();
        if (request.RunId is null && request.ExpectedSessionRevision is { } expectedSession && session.Revision != expectedSession)
            throw new SessionRevisionConflictException(request.SessionId, expectedSession, session.Revision);
        return session with { Runs = session.Runs.Select(RecoverInterrupted).ToArray() };
    }

    public ResumePlan Validate(AgentSession session, HarnessRunRequest request)
    {
        var resumeId = request.RunId;
        var revision = request.Revision;
        var decision = request.Decision;
        HumanInteraction? accepted = null;
        var paused = session.Runs.LastOrDefault(IsBlocking);
        if (resumeId is null && paused is not null) throw new SessionBusyException();
        AgentRun? previous = null;
        if (resumeId is not null)
        {
            previous = session.Runs.FirstOrDefault(item => item.Id == resumeId) ?? throw new KeyNotFoundException();
            if (previous.Workspace is { } bound && (bound.Id != session.WorkspaceId ||
                bound.Id is { } workspace && options.WorkspaceIdentity?.Invoke(workspace) != bound.Identity))
                throw new ApprovalConflictException();
            if (previous.Status == "needs_reconciliation") throw new ReconciliationConflictException();
            if (revision is { } expected)
            {
                if (previous.Status != "paused" || previous.Revision != expected || previous.Continuation is null)
                    throw new ApprovalConflictException();
                accepted = previous.Interactions.LastOrDefault(i => i.Receipt?.ResumeStatus is "accepted" or "started");
                if (accepted is not null)
                {
                    if (previous.Continuation.Pending.FirstOrDefault() is not { } frozen ||
                        frozen.OperationId != accepted.OperationId || frozen.ArgumentsHash != accepted.ArgumentsHash ||
                        ToolArguments.Hash(frozen.Call.Arguments) != accepted.ArgumentsHash) throw new ApprovalConflictException();
                    if (accepted.Kind == "approval")
                        decision = new(accepted.Id, accepted.Revision, accepted.Response!.Kind == "approve")
                            { OperationId = frozen.OperationId, ArgumentsHash = frozen.ArgumentsHash };
                }
            }
            else
            {
                var recorded = previous.Decisions.FirstOrDefault(item => item.Id == decision!.Id);
                if (recorded is not null)
                {
                    if (recorded != decision) throw new ApprovalConflictException();
                    var terminal = previous.Status switch
                    {
                        "waiting_for_human" => new AgentEvent(previous.ApprovalId is null ? "interaction_required" : "approval_required") { RunId = previous.Id },
                        "paused" => new AgentEvent("run_paused") { RunId = previous.Id },
                        _ => new AgentEvent("done") { RunId = previous.Id }
                    };
                    return new ResumePlan(previous, null, decision, terminal);
                }
                if (previous.Status != "waiting_for_human" || previous.ApprovalId != decision!.Id ||
                    previous.Revision != decision.Revision || previous.Continuation is null)
                    throw new ApprovalConflictException();
                var pendingDecision = previous.Continuation.Pending.FirstOrDefault();
                if (pendingDecision is null || decision.OperationId is { } operationId && pendingDecision.OperationId != operationId ||
                    decision.ArgumentsHash is { } hash && pendingDecision.ArgumentsHash != hash)
                    throw new ApprovalConflictException();
            }
        }
        return new ResumePlan(previous, accepted, decision, null);
    }

    public static string CompositionHash(HarnessOptions options, string compositionIdentity, AgentRun? previous,
        HarnessDefinition preset, ModelProviderRegistration registration,
        IReadOnlyDictionary<string, AgentTool> allowedTools, SkillSnapshot? skill)
    {
        string Hash(string approvalIdentity) => HarnessComposition.Hash(new
        {
            Pipeline = compositionIdentity, options.CompositionVersion,
            ToolPolicyVersion = 2,
            Approval = approvalIdentity,
            Workspace = HarnessCallbackIdentity.Describe(options.WorkspaceTools, options.WorkspaceToolsComponent),
            General = HarnessCallbackIdentity.Describe(options.GeneralTools, options.GeneralToolsComponent),
            Provider = new { registration.Id, registration.Revision },
            Plan = preset,
            Tools = allowedTools.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry => new { entry.Key, entry.Value.Revision, entry.Value.Semantics.Kind, entry.Value.Definition }).ToArray()
        });

        // Builder already binds every actual policy in Pipeline. Host callbacks use declarative
        // component identities (ID + version + semantic hash), never build-order-sensitive IL.
        var compositionHash = Hash(options.BuilderApproval ? "harness-builder-policy-v1" :
            HarnessCallbackIdentity.Describe(options.RequiresApproval, options.RequiresApprovalComponent));
        // Only a skill-bearing run binds the frozen content and host authorization.
        // The current catalog, file revisions and enablement apply to new loads only.
        if (skill is not null)
            compositionHash = HarnessComposition.Hash(new
            {
                Base = compositionHash, Skill = skill,
                Policy = HarnessCallbackIdentity.Describe(options.AllowSkill, options.AllowSkillComponent)
            });
        // Legacy stage-4 IL-fingerprint approval identifier kept only as a compatibility fallback.
        // Expiry: retire with the next composition schema version (target 2027-06-30).
        // Tool Kind is now part of the fingerprint. Fingerprints persisted before Kind was bound lack
        // that information and are intentionally rejected: recomputing them cannot prove that the
        // tool semantics stayed the same. The only exception is the isolated v0.2.0-rc.3 simple
        // builder approval compatibility below, which is accepted only when the old pipeline and
        // full old hash can be recomputed exactly with standard tools, ordinary approval and no
        // extra callbacks/Skill/Profile; all other older paused/reconciliation runs must be recreated.
        const string stage4Approval = "MinGo.Agents.Harness.HarnessBuilder+<>c__DisplayClass41_0:Boolean <Build>b__3(MinGo.Agents.Core.ToolCall):5214C5A88EB90649716EAA49A729906203AAB3B46220A6E847B3AB491CD1068F";
        var compatibleLegacy = skill is null && previous is not null && preset.Profile is null && options.BuilderApproval &&
            previous.CompositionHash == Hash(stage4Approval);
        // v0.2.0-rc.3 simple builders recorded an IL-based pipeline identity and a tool list without
        // Kind. Only exact recomputation from the current simple builder/approval delegates and
        // standard tools is accepted; the pre-fix HEAD sequence-based approval:N@1 identity is
        // ambiguous between different policies and is deliberately never accepted.
        if (!compatibleLegacy && previous is not null && previous.CompositionHash != compositionHash &&
            LegacyCompositionCompatibility.TryComputeHash(options, previous, preset, registration, allowedTools, skill, out var legacyHash) &&
            previous.CompositionHash == legacyHash)
            compatibleLegacy = true;
        if (previous is not null && previous.CompositionHash != compositionHash && !compatibleLegacy)
            throw new InvalidOperationException(previous.CompositionHash is null
                ? "This legacy run has no composition identity and cannot be resumed safely. Its history remains available."
                : "The run's execution composition has changed. Restore the original component versions before resuming.");
        return compositionHash;
    }

    public static void ValidateToolIdentity(AgentRun? previous, ApprovalDecision? decision, HumanInteraction? accepted,
        IReadOnlyDictionary<string, AgentTool> allowedTools)
    {
        if (accepted?.Kind == "question" && (!allowedTools.TryGetValue(accepted.ToolName, out var questionTool) ||
            questionTool.Semantics.Kind != ToolKind.AskUser)) throw new ApprovalConflictException();
        if (decision?.Approved == true && previous?.Continuation is { Pending.Count: > 0 } pending &&
            !allowedTools.ContainsKey(pending.Pending[0].Call.Name))
            throw new ApprovalConflictException();
    }
}

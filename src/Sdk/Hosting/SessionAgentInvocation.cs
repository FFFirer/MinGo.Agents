using System.Security.Cryptography;
using System.Text;
using MinGo.Agents.Harness;
using MinGo.Agents.Invocation;

namespace MinGo.Agents.Hosting;

/// <summary>Routes session operations to their actual owner. Queries of a remote session retain its durable local association.</summary>
public sealed class SessionAgentInvocation(RunHost host, RemoteAgentSessions remote, IAgentInvocation local) : IAgentInvocation
{
    // Individual session capability declarations are authoritative; the common facade guarantees local monitoring.
    public InvocationCapabilities Capabilities { get; } = new(false, false) { Query = true, Cancel = false, Resume = false, TaskResults = true };
    public InvocationCapabilities CapabilitiesFor(AgentSession session) => session.Remote is null
        ? local.Capabilities with { TaskResults = true }
        : (remote.Directory.FirstOrDefault(item => item.Id == session.Remote.BackendId)?.Capabilities ?? new(false, false) { Query = false, Cancel = false, Resume = false }) with { Query = true };
    public async Task<InvocationStatus> SubmitAsync(InvocationRequest request, CancellationToken ct = default)
    {
        var session = await Get(request.SessionId, ct);
        if (session.Remote is null) return await local.SubmitAsync(request, ct);
        if (request.RunId is not null || request.Prompt is null || request.Decision is not null || request.Reconciliation is not null) throw new ArgumentException("Invalid submission.");
        var result = await remote.SubmitAsync(session.Id, request.InvocationId, request.Prompt, session.Revision, ct, request.TaskId);
        return Status(result, request.InvocationId)!;
    }
    public async Task<InvocationStatus?> QueryAsync(Guid sessionId, Guid invocationId, CancellationToken ct = default)
    {
        var session = await Get(sessionId, ct);
        if (session.Remote is null) return await local.QueryAsync(sessionId, invocationId, ct);
        var run = session.Runs.FirstOrDefault(item => item.InvocationIds.Contains(invocationId));
        if (run is null) return null;
        // A response lost before the local operation link was saved stays unknown; never dispatch from a query.
        if (run.Remote!.Resolution is null && remote.Directory.FirstOrDefault(item => item.Id == session.Remote.BackendId)?.Capabilities.Query == true)
            session = await remote.RefreshAsync(sessionId, run.Id, ct);
        return Status(session, invocationId);
    }
    public Task<InvocationStatus> ResumeAsync(InvocationRequest request, CancellationToken ct = default) => Continue(request, "resume", ct);
    public Task<InvocationStatus> DecideAsync(InvocationRequest request, CancellationToken ct = default) => Continue(request, "decision", ct);
    public Task<InvocationStatus> ReconcileAsync(InvocationRequest request, CancellationToken ct = default) => Continue(request, "reconcile", ct);
    private async Task<InvocationStatus> Continue(InvocationRequest request, string kind, CancellationToken ct)
    {
        var session = await Get(request.SessionId, ct);
        if (session.Remote is null)
            return kind == "resume" ? await local.ResumeAsync(request, ct) : throw new NotSupportedException("Use the session approval/reconciliation contract.");
        var run = session.Runs.FirstOrDefault(item => item.Id == request.RunId) ?? throw new KeyNotFoundException();
        var operation = new RemoteRunCommand(request.InvocationId, kind, request.Revision,
            request.Decision?.Id, request.Decision?.Approved, request.Reconciliation?.Outcome, request.Reconciliation?.Evidence, request.Reconciliation?.Output);
        session = await remote.CommandAsync(session.Id, run.Id, operation, session.Revision, ct);
        return Status(session, request.InvocationId)!;
    }
    public async Task<InvocationStatus?> CancelAsync(Guid sessionId, Guid invocationId, CancellationToken ct = default)
    {
        var session = await Get(sessionId, ct);
        if (session.Remote is null) return await local.CancelAsync(sessionId, invocationId, ct);
        var run = session.Runs.FirstOrDefault(item => item.InvocationIds.Contains(invocationId));
        if (run is null) return null;
        if (run.Status is "completed" or "failed" or "cancelled") return Status(session, invocationId);
        var commandId = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"cancel/{sessionId:D}/{invocationId:D}"))[..16]);
        var command = run.Remote!.Commands.FirstOrDefault(item => item.Id == commandId) ?? new(commandId, "cancel", run.Remote.Revision);
        session = await remote.CommandAsync(sessionId, run.Id, command, session.Revision, ct);
        return Status(session, invocationId);
    }
    private async Task<AgentSession> Get(Guid id, CancellationToken ct) => await host.GetAsync(id, ct) ?? throw new KeyNotFoundException();
    private static InvocationStatus? Status(AgentSession session, Guid invocation)
    {
        var run = session.Runs.FirstOrDefault(item => item.InvocationIds.Contains(invocation));
        if (run?.Remote is not { } owner) return null;
        InvocationEvidence Map(RemoteTaskEvidence value) => new(value.Id, value.Kind, run.Id, $"remote:{value.RunId:D}:{value.Reference}", value.Description);
        return new(invocation, run.Id, owner.Resolution is null ? owner.State : run.Status, owner.Revision)
        {
            Output = run.Output,
            Approval = owner.ApprovalId is { } approval ? new(approval, owner.ApprovalSummary ?? "Remote approval") : null,
            Evidence = owner.TaskEvidence?.Select(Map).ToArray(),
            TaskResult = owner.TaskResult is { } task ? new(task.State, task.Summary, task.Evidence.Select(Map).ToArray()) : null
        };
    }
}

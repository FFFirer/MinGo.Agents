using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;
using MinGo.Agents.Invocation;

namespace MinGo.Agents.Hosting;

public sealed record RemoteAgentDescriptor(string Id, string Name, string Version, InvocationCapabilities Capabilities);
public sealed record RemoteAgentRegistration(RemoteAgentDescriptor Descriptor, string Identity, IAgentInvocation Client);
public sealed class RemoteAgentConflictException() : Exception("Remote operation or backend identity has changed.");

/// <summary>A complete agent session adapter. The remote agent owns its loop, history and tool policies.
/// Persist intent before I/O. Once intent exists, retries/restarts only query, even if dispatch never happened.</summary>
public sealed class RemoteAgentSessions
{
    private readonly ISessionStore store;
    private readonly IModelCallStore ledger;
    private readonly IReadOnlyDictionary<string, RemoteAgentRegistration> backends;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> gates = new();
    public RemoteAgentDescriptor[] Directory => backends.Values.Select(item => item.Descriptor).ToArray();

    public RemoteAgentSessions(ISessionStore store, IModelCallStore ledger, IEnumerable<RemoteAgentRegistration> backends)
    {
        this.store = store; this.ledger = ledger;
        var items = backends.ToArray();
        if (items.Any(item => string.IsNullOrWhiteSpace(item.Descriptor.Id) || string.IsNullOrWhiteSpace(item.Descriptor.Version) ||
            string.IsNullOrWhiteSpace(item.Identity) || item.Descriptor.Capabilities.HarnessInterception || item.Descriptor.Capabilities != item.Client.Capabilities))
            throw new ArgumentException("Invalid complete remote agent registration.");
        this.backends = items.ToDictionary(item => item.Descriptor.Id, StringComparer.Ordinal);
    }

    public Task<AgentSession> CreateAsync(string backendId, string? title = null, CancellationToken ct = default)
    {
        if (!backends.TryGetValue(backendId, out var backend)) throw new ArgumentException("Unknown remote agent.");
        if (title?.Length > 120) throw new ArgumentException("Invalid session title.");
        var session = new AgentSession(Guid.NewGuid(), string.IsNullOrWhiteSpace(title) ? backend.Descriptor.Name : title.Trim(), "",
            DateTimeOffset.UtcNow, [])
        {
            HarnessId = "remote:" + backendId, Plan = new("remote:" + backendId, backend.Descriptor.Name, "", [], 0),
            AutoCompressContext = false, Remote = new(backendId, backend.Descriptor.Version, backend.Identity, Guid.NewGuid())
        };
        return store.CommitAsync(session, null, ct);
    }

    public async Task<AgentSession> SubmitAsync(Guid sessionId, Guid operationId, string prompt, long revision, CancellationToken ct = default, string? taskId = null)
    {
        ValidateId(operationId);
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 32000) throw new ArgumentException("Invalid prompt.");
        return await Locked(sessionId, async session =>
        {
            var backend = Resolve(session);
            var duplicate = session.Runs.FirstOrDefault(run => run.InvocationIds.Contains(operationId));
            if (duplicate is not null)
            {
                if (duplicate.Input != prompt || duplicate.TaskId != taskId || duplicate.Remote?.Commands.FirstOrDefault()?.Id != operationId) throw new RemoteAgentConflictException();
                return duplicate == session.Runs.Last() ? await Query(session, duplicate, backend, ct) : session;
            }
            RequireRevision(session, revision);
            if (session.Runs.Any(run => !Terminal(run.Status))) throw new RemoteAgentConflictException();
            var run = new AgentRun(Guid.NewGuid(), "", prompt, DateTimeOffset.UtcNow, "needs_reconciliation", [])
            { TaskId = taskId, InvocationIds = [operationId], Remote = new(operationId) { Commands = [new(operationId, "submit")] } };
            session = await Save(session with { Runs = [.. session.Runs, run] }, ct);
            return await Observe(session, run, backend, async () => await backend.Client.SubmitAsync(new(session.Remote!.SessionId, operationId, prompt) { TaskId = taskId }, ct));
        }, ct);
    }

    public Task<AgentSession> RefreshAsync(Guid sessionId, Guid runId, CancellationToken ct = default) => Locked(sessionId,
        session => Query(session, Find(session, runId), Resolve(session), ct), ct);

    public Task<AgentSession> CommandAsync(Guid sessionId, Guid runId, RemoteRunCommand command, long revision, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidateId(command.Id);
        return Locked(sessionId, async session =>
        {
            var backend = Resolve(session); var run = Find(session, runId); var remote = run.Remote!;
            var duplicate = remote.Commands.FirstOrDefault(item => item.Id == command.Id);
            if (duplicate is not null)
            {
                if (duplicate != command) throw new RemoteAgentConflictException();
                return remote.State == "pending_confirmation" ? await Query(session, run, backend, ct) : session;
            }
            RequireRevision(session, revision);
            if (run != session.Runs.Last() || Terminal(run.Status) || remote.Resolution is not null) throw new RemoteAgentConflictException();
            if (command.Output?.Length > 32000 || command.DecisionId == Guid.Empty ||
                command.Kind != "reconcile" && (command.Outcome is not null || command.Evidence is not null || command.Output is not null) ||
                command.Kind != "decision" && (command.Approved is not null || command.DecisionId is not null))
                throw new ArgumentException("Invalid remote command fields.");
            var caps = backend.Descriptor.Capabilities;
            switch (command.Kind)
            {
                case "cancel" when caps.Cancel: break;
                case "resume" when caps.Resume && remote.State == "paused": break;
                case "decision" when caps.Approval && remote.State == "waiting_for_human" && remote.ApprovalId is not null && command.DecisionId == remote.ApprovalId && command.Approved is not null: break;
                case "reconcile" when caps.Reconciliation && remote.State == "needs_reconciliation": ValidateEvidence(command.Outcome, command.Evidence); break;
                default: throw new RemoteAgentConflictException();
            }
            if (command.Kind != "cancel" && (remote.RunId is null || remote.Revision is null || command.Revision != remote.Revision))
                throw new RemoteAgentConflictException();
            var originalInvocation = remote.InvocationId;
            remote = remote with { Commands = [.. remote.Commands, command], State = "pending_confirmation",
                InvocationId = command.Kind == "cancel" ? originalInvocation : command.Id };
            run = run with { Status = "needs_reconciliation", Remote = remote, InvocationIds = [.. run.InvocationIds, command.Id] };
            session = await Replace(session, run, ct);
            var request = new InvocationRequest(session.Remote!.SessionId, command.Id, RunId: remote.RunId, Revision: command.Revision)
            {
                TaskId = run.TaskId,
                Decision = command.Kind == "decision" ? new(command.DecisionId!.Value, command.Approved!.Value) : null,
                Reconciliation = command.Kind == "reconcile" ? new(command.Id, command.Outcome!, command.Evidence!, command.Output) : null
            };
            return await Observe(session, run, backend, async () => command.Kind switch
            {
                "cancel" => await backend.Client.CancelAsync(session.Remote.SessionId, originalInvocation, ct),
                "resume" => await backend.Client.ResumeAsync(request, ct),
                "decision" => await backend.Client.DecideAsync(request, ct),
                _ => await backend.Client.ReconcileAsync(request, ct)
            });
        }, ct);
    }

    /// <summary>Local evidence settles an unconfirmable result; it never dispatches, resumes or fabricates remote usage.</summary>
    public Task<AgentSession> ResolveAsync(Guid sessionId, Guid runId, RemoteRunResolution decision, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(decision);
        ValidateId(decision.Id); ValidateEvidence(decision.Outcome, decision.Evidence);
        if (decision.Output?.Length > 32000) throw new ArgumentException("Resolution output is too long.");
        return Locked(sessionId, async session =>
        {
            var run = Find(session, runId); var remote = run.Remote!;
            if (remote.Resolution is { } existing)
            {
                if (existing != decision) throw new RemoteAgentConflictException();
                return session;
            }
            RequireRevision(session, decision.Revision);
            if (run != session.Runs.Last() || remote.State != "pending_confirmation" || remote.InvocationId != decision.InvocationId)
                throw new RemoteAgentConflictException();
            run = run with { Remote = remote with { Resolution = decision } };
            return await Apply(session, run, null, new(remote.InvocationId, remote.RunId,
                decision.Outcome == "completed" ? "completed" : "cancelled", remote.Revision) { Output = decision.Output });
        }, ct);
    }

    private RemoteAgentRegistration Resolve(AgentSession session)
    {
        var binding = session.Remote ?? throw new ArgumentException("Not a remote session.");
        if (!backends.TryGetValue(binding.BackendId, out var backend) || binding.Version != backend.Descriptor.Version || binding.Identity != backend.Identity)
            throw new RemoteAgentConflictException();
        return backend;
    }
    private async Task<AgentSession> Query(AgentSession session, AgentRun run, RemoteAgentRegistration backend, CancellationToken ct)
    {
        if (run.Remote!.Resolution is not null) return session;
        return await Observe(session, run, backend, () => backend.Descriptor.Capabilities.Query
            ? backend.Client.QueryAsync(session.Remote!.SessionId, run.Remote.InvocationId, ct) : Task.FromResult<InvocationStatus?>(null));
    }
    private async Task<AgentSession> Observe(AgentSession session, AgentRun run, RemoteAgentRegistration backend, Func<Task<InvocationStatus?>> operation)
    {
        InvocationStatus? result;
        try { result = await operation(); }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or TimeoutException or JsonException or InvalidDataException)
        { result = null; }
        if (result is null || result.State == "pending_confirmation")
        {
            // Never downgrade already committed terminal evidence because a later lookup is temporarily unavailable.
            if (Terminal(run.Status)) return session;
            result = new(run.Remote!.InvocationId, run.Remote.RunId, "pending_confirmation", run.Remote.Revision);
        }
        return await Apply(session, run, backend, result);
    }
    private async Task<AgentSession> Apply(AgentSession session, AgentRun run, RemoteAgentRegistration? backend, InvocationStatus status)
    {
        var remote = run.Remote!;
        if (status.InvocationId != remote.InvocationId || status.RunId == Guid.Empty || status.Revision < 0 ||
            remote.RunId is { } known && status.RunId is { } reported && known != reported ||
            remote.Revision is { } previous && status.Revision is { } current && current < previous ||
            status.State is not ("running" or "completed" or "failed" or "cancelled" or "paused" or "waiting_for_human" or "needs_reconciliation" or "pending_confirmation" or "rejected" or "error") ||
            Terminal(run.Status) && status.State != remote.State || status.Output?.Length > 100000 || status.Approval?.Summary.Length > 16000 || status.Inspection?.Length > 16000)
            throw new RemoteAgentConflictException();
        using var saving = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        if (backend?.Descriptor.Capabilities.ModelCalls == true && status.ModelCalls is { } reportedCalls)
        {
            if (reportedCalls.Count > 2048 || reportedCalls.Select(call => call.Id).Distinct().Count() != reportedCalls.Count) throw new RemoteAgentConflictException();
            var entries = (await ledger.ListAsync(session.Id, saving.Token)).ToDictionary(entry => entry.Call.Id);
            foreach (var call in reportedCalls)
            {
                if (call.Id == Guid.Empty || call.Revision < 0 || call.Input < 0 || call.Output < 0 || call.EndedAt < call.StartedAt ||
                    call.Status is not ("running" or "completed" or "failed" or "cancelled" or "interrupted")) throw new RemoteAgentConflictException();
                // Namespaced remote call identity prevents collisions with local calls and across sessions/backends.
                var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"remote/{session.Id:D}/{call.Id:D}"))[..16]);
                var modelCall = new ModelCall(id, 0, "remote:" + session.Remote!.BackendId, "remote", call.StartedAt)
                { EndedAt = call.EndedAt, Status = call.Status, Usage = new(call.Input, call.Output), Purpose = "remote" };
                var entry = new ModelCallEntry(session.Id, run.Id, null, session.HarnessId, modelCall, call.Revision, DateTimeOffset.UtcNow);
                if (entries.TryGetValue(id, out var existing) && existing.Revision == entry.Revision &&
                    (existing.Call.StartedAt != modelCall.StartedAt || existing.Call.EndedAt != modelCall.EndedAt || existing.Call.Status != modelCall.Status || existing.Call.Usage != modelCall.Usage))
                    throw new RemoteAgentConflictException();
                await ledger.UpsertAsync(entry, saving.Token);
            }
        }
        var state = status.State;
        if (backend?.Descriptor.Capabilities.TaskResults == true)
        {
            var evidence = status.Evidence ?? [];
            if (evidence.Count > 128 || evidence.Any(item => item is null || item.RunId != (status.RunId ?? remote.RunId) ||
                item.Kind is not ("tool" or "artifact") || string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Reference) || item.Reference.Length > 4000 || item.Description?.Length > 4000) ||
                status.TaskResult is { } task && (task.State is not ("completed" or "waiting_for_user" or "waiting_external" or "blocked") || task.Summary?.Length > 16000 || task.Evidence is null ||
                    task.Evidence.Any(item => !evidence.Contains(item)))) throw new RemoteAgentConflictException();
            RemoteTaskEvidence Map(InvocationEvidence item) => new(item.Id, item.Kind, item.RunId, item.Reference, item.Description);
            remote = remote with { TaskEvidence = evidence.Select(Map).ToArray(), TaskResult = status.TaskResult is { } value
                ? new(value.State, value.Summary, value.Evidence.Select(Map).ToArray()) : null };
        }
        var localState = state == "pending_confirmation" ? "needs_reconciliation" : state is "error" or "rejected" ? "failed" : state;
        remote = remote with { RunId = status.RunId ?? remote.RunId, Revision = status.Revision ?? remote.Revision,
            State = backend is null && remote.Resolution is not null ? remote.State : state,
            ApprovalId = backend?.Descriptor.Capabilities.Approval == true ? status.Approval?.Id : null,
            ApprovalSummary = backend?.Descriptor.Capabilities.Approval == true ? status.Approval?.Summary : null,
            Inspection = backend?.Descriptor.Capabilities.Inspection == true ? status.Inspection : null,
            UsageReported = remote.UsageReported || backend?.Descriptor.Capabilities.ModelCalls == true && status.ModelCalls is not null };
        run = run with { Remote = remote, Status = localState, Output = status.Output ?? run.Output,
            EndedAt = Terminal(localState) ? run.EndedAt ?? DateTimeOffset.UtcNow : null,
            ModelCalls = (await ledger.ListAsync(session.Id, saving.Token)).Where(entry => entry.RunId == run.Id).Select(entry => entry.Call).ToArray() };
        if (localState == "completed")
        {
            var messages = session.Messages.ToList();
            if (run.AssistantMessageIndex is { } index) messages[index] = new("assistant", run.Output ?? "");
            else { messages.Add(new("user", run.Input)); messages.Add(new("assistant", run.Output ?? "")); run = run with { AssistantMessageIndex = messages.Count - 1 }; }
            session = session with { Messages = messages.ToArray() };
        }
        return await Replace(session, run, saving.Token);
    }
    private async Task<AgentSession> Locked(Guid id, Func<AgentSession, Task<AgentSession>> action, CancellationToken ct)
    {
        var gate = gates.GetOrAdd(id, static _ => new(1));
        if (!await gate.WaitAsync(0, ct)) throw new SessionBusyException();
        try
        {
            var session = await store.GetAsync(id, ct) ?? throw new KeyNotFoundException();
            if (session.Remote is null) throw new ArgumentException("Not a remote session.");
            return await action(session);
        }
        finally { gate.Release(); }
    }
    private Task<AgentSession> Save(AgentSession session, CancellationToken ct) => store.CommitAsync(session with { UpdatedAt = DateTimeOffset.UtcNow }, session.Revision, ct);
    private Task<AgentSession> Replace(AgentSession session, AgentRun run, CancellationToken ct)
    {
        var next = session with { Runs = session.Runs.Select(item => item.Id == run.Id ? run : item).ToArray() };
        return JsonSerializer.Serialize(next) == JsonSerializer.Serialize(session) ? Task.FromResult(session) : Save(next, ct);
    }
    private static AgentRun Find(AgentSession session, Guid runId) => session.Runs.FirstOrDefault(run => run.Id == runId && run.Remote is not null) ?? throw new KeyNotFoundException();
    private static void RequireRevision(AgentSession session, long expected) { if (session.Revision != expected) throw new SessionRevisionConflictException(session.Id, expected, session.Revision); }
    private static void ValidateId(Guid id) { if (id == Guid.Empty) throw new ArgumentException("An operation ID is required."); }
    private static void ValidateEvidence(string? outcome, string? evidence)
    { if (outcome is not ("completed" or "not_applied") || string.IsNullOrWhiteSpace(evidence) || evidence.Length > 8000) throw new ArgumentException("An outcome and evidence are required."); }
    private static bool Terminal(string state) => state is "completed" or "cancelled" or "failed";
}

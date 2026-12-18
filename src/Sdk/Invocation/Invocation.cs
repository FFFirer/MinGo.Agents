using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace MinGo.Agents.Invocation;

/// <summary>Query capability. When disabled, QueryAsync never contacts the backend: a recorded claim yields pending_confirmation and an unknown invocation yields null.</summary>
public sealed record InvocationQueryCapabilities(bool Enabled);
/// <summary>Continuation control capabilities: cancel, resume, approval decisions and reconciliation.</summary>
public sealed record InvocationControlCapabilities(bool Cancel, bool Resume, bool Approval, bool Reconciliation);
/// <summary>Inspection capabilities: inspection text, model call metadata and task results.</summary>
public sealed record InvocationInspectionCapabilities(bool Inspection, bool ModelCalls, bool TaskResults);
public sealed record InvocationCapabilities(bool HarnessInterception, bool IdempotentSubmission)
{
    public bool Query { get; init; } = true;
    public bool Cancel { get; init; } = true;
    public bool Resume { get; init; } = true;
    public bool Approval { get; init; }
    public bool Reconciliation { get; init; }
    public bool Inspection { get; init; }
    public bool ModelCalls { get; init; }
    public bool TaskResults { get; init; }

    // Grouped views over the flat wire fields; serialization keeps the existing flat property set.
    [System.Text.Json.Serialization.JsonIgnore]
    public InvocationQueryCapabilities QueryCapabilities => new(Query);
    [System.Text.Json.Serialization.JsonIgnore]
    public InvocationControlCapabilities Control => new(Cancel, Resume, Approval, Reconciliation);
    [System.Text.Json.Serialization.JsonIgnore]
    public InvocationInspectionCapabilities InspectionCapabilities => new(Inspection, ModelCalls, TaskResults);
}
public sealed record InvocationRequest(Guid SessionId, Guid InvocationId, string? Prompt = null,
    Guid? RunId = null, int? Revision = null)
{
    public InvocationDecision? Decision { get; init; }
    public InvocationReconciliation? Reconciliation { get; init; }
    public string? TaskId { get; init; }
}
public sealed record InvocationDecision(Guid Id, bool Approved);
public sealed record InvocationReconciliation(Guid Id, string Outcome, string Evidence, string? Output = null);
public sealed record InvocationApproval(Guid Id, string Summary);
public sealed record InvocationModelCall(Guid Id, long Revision, DateTimeOffset StartedAt, DateTimeOffset? EndedAt,
    string Status, long? Input, long? Output);
public sealed record InvocationStatus(Guid InvocationId, Guid? RunId, string State, int? Revision = null)
{
    public string? Output { get; init; }
    public string? InteractionKind { get; init; }
    public InvocationApproval? Approval { get; init; }
    public string? Inspection { get; init; }
    public IReadOnlyList<InvocationModelCall>? ModelCalls { get; init; }
    public IReadOnlyList<InvocationEvidence>? Evidence { get; init; }
    public InvocationTaskResult? TaskResult { get; init; }
}

public interface IAgentInvocation
{
    InvocationCapabilities Capabilities { get; }
    Task<InvocationStatus> SubmitAsync(InvocationRequest request, CancellationToken ct = default);
    /// <summary>Returns recorded state. When query capability is disabled, the backend is not contacted:
    /// a recorded claim yields pending_confirmation and an unknown invocation yields null.</summary>
    Task<InvocationStatus?> QueryAsync(Guid sessionId, Guid invocationId, CancellationToken ct = default);
    Task<InvocationStatus?> CancelAsync(Guid sessionId, Guid invocationId, CancellationToken ct = default);
    Task<InvocationStatus> ResumeAsync(InvocationRequest request, CancellationToken ct = default);
    Task<InvocationStatus> DecideAsync(InvocationRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    Task<InvocationStatus> ReconcileAsync(InvocationRequest request, CancellationToken ct = default) => throw new NotSupportedException();
}

// Use a dedicated directory for each backend identity. A claim is written before dispatch
// and survives a lost response, so a duplicate can only query the original operation.
public sealed class InvocationClient(string directory, IInvocationBackend backend) : IAgentInvocation
{
    public InvocationCapabilities Capabilities => backend.Capabilities;

    public Task<InvocationStatus> SubmitAsync(InvocationRequest request, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        if (request.RunId is not null || request.Revision is not null || request.Decision is not null || request.Reconciliation is not null)
            throw new ArgumentException("A submission starts a new run.", nameof(request));
        return DispatchAsync(request, ct);
    }

    public Task<InvocationStatus> ResumeAsync(InvocationRequest request, CancellationToken ct = default)
    {
        if (!Capabilities.Control.Resume || request.Decision is not null || request.Reconciliation is not null) throw new NotSupportedException();
        if (request.Prompt is not null || request.RunId is null || request.RunId == Guid.Empty ||
            request.Revision is null or < 0)
            throw new ArgumentException("A resume requires a run ID and revision.", nameof(request));
        return DispatchAsync(request, ct);
    }

    public Task<InvocationStatus> DecideAsync(InvocationRequest request, CancellationToken ct = default)
    {
        if (!Capabilities.Control.Approval || request.Decision is null || request.Reconciliation is not null) throw new NotSupportedException();
        ValidateContinuation(request); return DispatchAsync(request, ct);
    }
    public Task<InvocationStatus> ReconcileAsync(InvocationRequest request, CancellationToken ct = default)
    {
        if (!Capabilities.Control.Reconciliation || request.Reconciliation is null || request.Decision is not null) throw new NotSupportedException();
        ValidateContinuation(request); return DispatchAsync(request, ct);
    }
    private static void ValidateContinuation(InvocationRequest request)
    {
        if (request.Prompt is not null || request.RunId is null || request.RunId == Guid.Empty || request.Revision is null or < 0)
            throw new ArgumentException("A remote continuation requires a run ID and revision.");
    }

    private async Task<InvocationStatus> DispatchAsync(InvocationRequest request, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(request.SessionId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(request.InvocationId, Guid.Empty);
        var path = PathFor(request.SessionId, request.InvocationId);
        if (!await WriteAsync(path, request, ct))
        {
            var original = await ReadAsync<InvocationRequest>(path, ct);
            if (request != original)
                throw new InvalidOperationException("Invocation ID already belongs to a different request.");
            return (await QueryAsync(request.SessionId, request.InvocationId, ct))!;
        }

        return await ObserveAsync(request, () => backend.DispatchAsync(request, ct), ct);
    }

    public Task<InvocationStatus?> QueryAsync(Guid sessionId, Guid invocationId, CancellationToken ct = default) =>
        LookupAsync(sessionId, invocationId, Capabilities.QueryCapabilities.Enabled ? backend.QueryAsync : static (_, _, _) => Task.FromResult<InvocationStatus?>(null), ct);

    public Task<InvocationStatus?> CancelAsync(Guid sessionId, Guid invocationId, CancellationToken ct = default) =>
        Capabilities.Control.Cancel ? LookupAsync(sessionId, invocationId, backend.CancelAsync, ct) : throw new NotSupportedException();

    private async Task<InvocationStatus?> LookupAsync(Guid sessionId, Guid invocationId,
        Func<Guid, Guid, CancellationToken, Task<InvocationStatus?>> operation, CancellationToken ct)
    {
        var request = await ReadAsync<InvocationRequest>(PathFor(sessionId, invocationId), ct);
        return request is null ? null : await ObserveAsync(request, () => operation(sessionId, invocationId, ct), ct);
    }

    private async Task<InvocationStatus> ObserveAsync(InvocationRequest request,
        Func<Task<InvocationStatus?>> operation, CancellationToken ct)
    {
        var path = PathFor(request.SessionId, request.InvocationId) + ".run";
        InvocationStatus? status = null;
        try { status = await operation(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (TimeoutException) { }
        catch (HttpRequestException exception) when (exception.StatusCode is null or >= HttpStatusCode.InternalServerError) { }

        if (status is not null && (status.InvocationId != request.InvocationId || status.RunId == Guid.Empty || status.Revision < 0))
            throw new InvalidDataException("Backend returned a different invocation ID.");
        if (status?.RunId is { } runId)
        {
            if (request.RunId is { } expected && expected != runId)
                throw new InvalidDataException("Backend returned a different run ID.");
            await WriteAsync(path, new RunLink(runId), ct);
        }

        var link = await ReadAsync<RunLink>(path, ct);
        if (status?.RunId is { } reported && link?.RunId != reported)
            throw new InvalidDataException("Backend changed the run ID.");
        return status is null
            ? new(request.InvocationId, link?.RunId ?? request.RunId, "pending_confirmation")
            : status with { RunId = status.RunId ?? link?.RunId ?? request.RunId };
    }

    private string PathFor(Guid sessionId, Guid invocationId) =>
        Path.Combine(directory, $"{sessionId:N}-{invocationId:N}.json");

    private static async Task<T?> ReadAsync<T>(string path, CancellationToken ct) where T : class
    {
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<T>(stream, cancellationToken: ct);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static async Task<bool> WriteAsync<T>(string path, T value, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = File.Create(temporary))
            {
                await JsonSerializer.SerializeAsync(stream, value, cancellationToken: ct);
                stream.Flush(flushToDisk: true);
            }

            ct.ThrowIfCancellationRequested();
            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path)) { return false; }
            return true;
        }
        finally { File.Delete(temporary); }
    }

    private sealed record RunLink(Guid RunId);
}

public interface IInvocationBackend
{
    InvocationCapabilities Capabilities { get; }
    Task<InvocationStatus?> DispatchAsync(InvocationRequest request, CancellationToken ct);
    Task<InvocationStatus?> QueryAsync(Guid sessionId, Guid invocationId, CancellationToken ct);
    Task<InvocationStatus?> CancelAsync(Guid sessionId, Guid invocationId, CancellationToken ct);
}

public sealed class HttpInvocationBackend(HttpClient http, InvocationCapabilities capabilities) : IInvocationBackend
{
    public InvocationCapabilities Capabilities => capabilities;

    public Task<InvocationStatus?> DispatchAsync(InvocationRequest request, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, Route(request.SessionId, request.InvocationId) +
            (request.Decision is not null ? "/decision" : request.Reconciliation is not null ? "/reconcile" : request.RunId is null ? "" : "/resume"), JsonContent.Create(request), ct);

    public Task<InvocationStatus?> QueryAsync(Guid sessionId, Guid invocationId, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, Route(sessionId, invocationId), null, ct);

    public Task<InvocationStatus?> CancelAsync(Guid sessionId, Guid invocationId, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, Route(sessionId, invocationId) + "/cancel", null, ct);

    private static string Route(Guid sessionId, Guid invocationId) =>
        $"sessions/{sessionId:D}/invocations/{invocationId:D}";

    private async Task<InvocationStatus?> SendAsync(HttpMethod method, string route, HttpContent? content,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, route) { Content = content };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound && content is null) return null;
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(2 * 1024 * 1024, ct);
        return await response.Content.ReadFromJsonAsync<InvocationStatus>(cancellationToken: ct);
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MinGo.Agents.Harness;

namespace MinGo.Agents.Invocation;

public sealed record InvocationCapabilities(bool HarnessInterception, bool IdempotentSubmission);
public sealed record InvocationRequest(Guid SessionId, Guid InvocationId, string? Prompt = null,
    Guid? RunId = null, int? Revision = null);
public sealed record InvocationStatus(Guid InvocationId, Guid? RunId, string State, int? Revision = null)
{
    public string? Output { get; init; }
}

public interface IAgentInvocation
{
    InvocationCapabilities Capabilities { get; }
    Task<InvocationStatus> SubmitAsync(InvocationRequest request, CancellationToken ct = default);
    Task<InvocationStatus?> QueryAsync(Guid sessionId, Guid invocationId, CancellationToken ct = default);
    Task<InvocationStatus?> CancelAsync(Guid sessionId, Guid invocationId, CancellationToken ct = default);
    Task<InvocationStatus> ResumeAsync(InvocationRequest request, CancellationToken ct = default);
}

// Use a dedicated directory for each backend identity. A claim is written before dispatch
// and survives a lost response, so a duplicate can only query the original operation.
public sealed class InvocationClient(string directory, IInvocationBackend backend) : IAgentInvocation
{
    public InvocationCapabilities Capabilities => backend.Capabilities;

    public Task<InvocationStatus> SubmitAsync(InvocationRequest request, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        if (request.RunId is not null || request.Revision is not null)
            throw new ArgumentException("A submission starts a new run.", nameof(request));
        return DispatchAsync(request, ct);
    }

    public Task<InvocationStatus> ResumeAsync(InvocationRequest request, CancellationToken ct = default)
    {
        if (request.Prompt is not null || request.RunId is null || request.RunId == Guid.Empty ||
            request.Revision is null or < 0)
            throw new ArgumentException("A resume requires a run ID and revision.", nameof(request));
        return DispatchAsync(request, ct);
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
        LookupAsync(sessionId, invocationId, backend.QueryAsync, ct);

    public Task<InvocationStatus?> CancelAsync(Guid sessionId, Guid invocationId, CancellationToken ct = default) =>
        LookupAsync(sessionId, invocationId, backend.CancelAsync, ct);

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

        if (status is not null && status.InvocationId != request.InvocationId)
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

public sealed class LocalInvocationBackend(Hosting.RunHost host) : IInvocationBackend
{
    public InvocationCapabilities Capabilities { get; } = new(true, true);

    public async Task<InvocationStatus?> DispatchAsync(InvocationRequest request, CancellationToken ct)
    {
        var existing = await QueryAsync(request.SessionId, request.InvocationId, ct);
        if (existing is not null) return existing;
        if (!host.Invoke(request.SessionId, request.InvocationId, request.Prompt, request.RunId, request.Revision))
            return new(request.InvocationId, request.RunId, "rejected");
        return await QueryAsync(request.SessionId, request.InvocationId, ct);
    }

    public async Task<InvocationStatus?> QueryAsync(Guid sessionId, Guid invocationId, CancellationToken ct)
    {
        var execution = host.Find(sessionId, invocationId)?.Status();
        var session = await host.GetAsync(sessionId, ct);
        var run = session?.Runs.FirstOrDefault(item => item.InvocationIds.Contains(invocationId));
        if (execution is null && run is null) return null;
        var state = execution is { Terminal: null } ? "running" :
            execution?.Terminal?.Type == "stopped" ? "cancelled" :
            execution?.Terminal?.Type == "error" ? "error" :
            run?.Status ?? execution?.Terminal?.Type ?? "running";
        return new(invocationId, run?.Id, state, run?.Revision) { Output = run?.Output };
    }

    public Task<InvocationStatus?> CancelAsync(Guid sessionId, Guid invocationId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        host.Stop(sessionId, invocationId);
        return QueryAsync(sessionId, invocationId, ct);
    }
}

public sealed class HttpInvocationBackend(HttpClient http, InvocationCapabilities capabilities) : IInvocationBackend
{
    public InvocationCapabilities Capabilities => capabilities;

    public Task<InvocationStatus?> DispatchAsync(InvocationRequest request, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, Route(request.SessionId, request.InvocationId) +
            (request.RunId is null ? "" : "/resume"), JsonContent.Create(request), ct);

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
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound && content is null) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<InvocationStatus>(cancellationToken: ct);
    }
}

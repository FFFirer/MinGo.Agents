using System.Net;
using System.Net.Http.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;
using MinGo.Agents.Hosting;
using MinGo.Agents.Invocation;

internal static class InvocationContracts
{
    public static async Task VerifyAsync(string directory)
    {
        foreach (var mode in new[] { "local", "http-idempotent", "http-no-guarantee" })
        {
            await StableIdentityAndSideEffectsAsync(Path.Combine(directory, mode), mode);
            Console.WriteLine($"Invocation ({mode}): stable lookup, resume, cancellation, one side effect");
        }
    }

    private static async Task StableIdentityAndSideEffectsAsync(string directory, string mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var toolCall = new ToolCall("effect", "utc_time", "{}");
        var toolMessage = new AgentMessage("assistant", "") { Calls = [toolCall] };
        var execution = new ToolExecution(0, toolCall, "running");
        var interrupted = new AgentRun(Guid.NewGuid(), "fake", "resume", DateTimeOffset.UtcNow, "running", [execution])
        {
            Continuation = new ToolContinuation(0, 0, [toolMessage], [execution])
        };
        var effects = 0;
        var tool = AgentTool.UtcTime with { Execute = (_, _) =>
        {
            Interlocked.Increment(ref effects);
            return ValueTask.FromResult("effect");
        } };
        var blocking = new BlockingProvider();
        var provider = new ScriptedProvider([toolMessage, new("assistant", "done"), new("assistant", "resumed")]);
        var storePath = Path.Combine(directory, "sessions");
        var store = new FileSessionStore(storePath);
        var plan = new HarnessDefinition("general", "General", "", ["utc_time"], 2);
        AgentRuntime CreateRuntime(ISessionStore sessions) => AgentRuntime.CreateDirect(sessions,
            [new("fake", provider), new("blocking", blocking)],
            [new("fake", "fake", "fake"), new("blocking", "blocking", "blocking")],
            tools: [tool], harnesses: [plan]);
        var runtime = CreateRuntime(store);
        var submitted = await runtime.CreateAsync("fake", null, plan.Id, ct: ct);
        var recovering = await runtime.CreateAsync("fake", null, plan.Id, ct: ct);
        var cancelling = await runtime.CreateAsync("blocking", null, plan.Id, ct: ct);
        var local = new LocalInvocationBackend(new RunHost(runtime, ct,
            reportError: (sessionId, error) =>
            {
                if (sessionId != cancelling.Id || error != nameof(OperationCanceledException))
                    Console.Error.WriteLine($"Invocation fixture ({mode}, {sessionId}): {error}");
            }));
        using var handler = new SimulatedTransport(local);
        using var http = new HttpClient(handler) { BaseAddress = new("https://invocation.invalid/") };
        IInvocationBackend backend = mode == "local" ? local :
            new HttpInvocationBackend(http, new(false, mode == "http-idempotent"));
        var journal = Path.Combine(directory, "invocations");
        var client = new InvocationClient(journal, backend);
        var request = new InvocationRequest(submitted.Id, Guid.NewGuid(), "execute tool");
        var accepted = await client.SubmitAsync(request, ct);
        if (mode != "local")
            Check(accepted is { State: "pending_confirmation", RunId: null }, "Lost response did not leave a pending invocation.");

        client = new InvocationClient(journal, backend);
        if (mode != "local")
        {
            var unresolved = await client.SubmitAsync(request, ct);
            Check(unresolved.State == "pending_confirmation" && handler.Submissions == 1,
                "A transient lookup miss caused the client to resubmit.");
        }

        var completed = await WaitAsync(client, request, "completed", ct);
        Check(completed.RunId == request.InvocationId, "Stable lookup did not recover the backend run ID.");
        var duplicates = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => client.SubmitAsync(request, ct)));
        Check(duplicates.All(item => item == completed) && effects == 1, "Duplicate submissions repeated the effect.");
        if (mode != "local")
            Check(handler.Submissions == 1 && handler.LastQueryId == request.InvocationId &&
                client.Capabilities.IdempotentSubmission == (mode == "http-idempotent"),
                "HTTP did not use the stable ID or sent a second submission.");

        var submittedRun = (await runtime.GetAsync(submitted.Id, ct))!.Runs.Single();
        execution = submittedRun.Tools.Single() with { Status = "running", Result = null, OriginalResult = null, ProjectionInput = null };
        interrupted = interrupted with { CompositionHash = submittedRun.CompositionHash, Tools = [execution],
            Continuation = interrupted.Continuation! with { Pending = [execution] } };
        await store.CommitAsync(recovering with { Runs = [interrupted] }, recovering.Revision, ct);
        var unknown = (await runtime.GetAsync(recovering.Id, ct))!.Runs.Single();
        var verified = await runtime.ReconcileAsync(recovering.Id, unknown.Id,
            new(Guid.NewGuid(), unknown.Revision, execution.OperationId, execution.ArgumentsHash!, false, "Fixture verified this call was not applied."), ct);
        var paused = verified.Runs.Single();
        var resume = new InvocationRequest(recovering.Id, Guid.NewGuid(), RunId: paused.Id, Revision: paused.Revision);
        await client.ResumeAsync(resume, ct);
        var resumed = await WaitAsync(client, resume, "completed", ct);
        Check(resumed.RunId == paused.Id && resumed.Revision > paused.Revision &&
            await client.ResumeAsync(resume, ct) == resumed && effects == 1,
            "Resume changed run identity, failed to advance, or repeated an uncertain effect.");

        var cancel = new InvocationRequest(cancelling.Id, Guid.NewGuid(), "cancel me");
        await client.SubmitAsync(cancel, ct);
        await blocking.Entered.Task.WaitAsync(ct);
        Check(await client.CancelAsync(cancel.SessionId, cancel.InvocationId, ct) is not null, "Cancel missed the active run.");
        var cancelled = await WaitAsync(client, cancel, "cancelled", ct);
        Check(cancelled.RunId == cancel.InvocationId && effects == 1, "Cancellation changed identity or effects.");

        var reopened = new InvocationClient(journal,
            new LocalInvocationBackend(new RunHost(CreateRuntime(new FileSessionStore(storePath)), ct)));
        if (mode == "local")
            Check(await reopened.QueryAsync(resume.SessionId, resume.InvocationId, ct) == resumed &&
                await reopened.SubmitAsync(request, ct) == completed && effects == 1,
                "Reopening the host lost the durable association or dispatched a duplicate.");
    }

    private static async Task<InvocationStatus> WaitAsync(IAgentInvocation client, InvocationRequest request,
        string state, CancellationToken ct)
    {
        while (true)
        {
            var current = await client.QueryAsync(request.SessionId, request.InvocationId, ct);
            if (current?.State == state) return current;
            if (current?.State is "error" or "failed" or "rejected")
                throw new InvalidOperationException($"Expected {state}, received {current.State}.");
            await Task.Delay(10, ct);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class SimulatedTransport(IInvocationBackend service) : HttpMessageHandler
    {
        public int Submissions { get; private set; }
        private bool missFirstQuery;
        public Guid LastQueryId { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var parts = request.RequestUri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var sessionId = Guid.Parse(parts[1]);
            var invocationId = Guid.Parse(parts[3]);
            InvocationStatus? status;
            if (request.Method == HttpMethod.Get)
            {
                LastQueryId = invocationId;
                if (missFirstQuery)
                {
                    missFirstQuery = false;
                    return new(HttpStatusCode.NotFound);
                }
                status = await service.QueryAsync(sessionId, invocationId, ct);
            }
            else if (parts.Length == 5 && parts[4] == "cancel")
                status = await service.CancelAsync(sessionId, invocationId, ct);
            else
            {
                var command = (await request.Content!.ReadFromJsonAsync<InvocationRequest>(ct))!;
                Check(command.SessionId == sessionId && command.InvocationId == invocationId, "Route and payload IDs differ.");
                status = await service.DispatchAsync(command, ct);
                if (command.Prompt == "execute tool")
                {
                    Submissions++;
                    if (Submissions == 1)
                    {
                        missFirstQuery = true;
                        throw new TaskCanceledException("Response timed out after acceptance.");
                    }
                }
            }

            return status is null
                ? new(HttpStatusCode.NotFound)
                : new(HttpStatusCode.OK) { Content = JsonContent.Create(status) };
        }
    }
}

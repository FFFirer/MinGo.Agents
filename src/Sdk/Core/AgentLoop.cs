using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;

namespace MinGo.Agents.Core;

public sealed class AgentLoop
{
    private int started;
    private readonly List<ModelCall> modelCalls = [];
    private readonly List<ToolExecution> executions = [];
    private readonly StringBuilder response = new();

    public IReadOnlyList<ModelCall> ModelCalls => modelCalls.AsReadOnly();
    public IReadOnlyList<ToolExecution> Tools => executions.AsReadOnly();
    public IReadOnlyList<AgentMessage> ToolMessages { get; private set; } = [];
    public ToolContinuation? Continuation { get; private set; }
    public ToolContinuation? Progress { get; private set; }
    public string Output => response.ToString();
    /// <summary>The outcome after the stream ends or its enumerator is disposed.</summary>
    public AgentLoopResult? Result { get; private set; }

    /// <summary>Streams the execution of a single loop.</summary>
    /// <remarks>
    /// The tool budget counts model rounds that request tools. Multiple calls in one round share that round.
    /// With tool-free finishing enabled, the last model request may supply a final answer after the budget is spent.
    /// Failures still propagate through enumeration, and <see cref="Result"/> records the outcome.
    /// </remarks>
    public async IAsyncEnumerable<AgentEvent> RunAsync(Guid conversationId, Guid runId, IModelProvider provider,
        AgentModel model, IReadOnlyList<AgentMessage> messages, IReadOnlyDictionary<string, AgentTool> allowedTools,
        int maxToolRounds = 3, bool finishWithoutTools = true, string? stageId = null,
        Func<CancellationToken, Task>? checkpoint = null, Func<ModelCall, ModelCost?>? price = null,
        [EnumeratorCancellation] CancellationToken ct = default, ToolContinuation? resume = null,
        bool approved = false, Func<ToolCall, bool>? requiresApproval = null, string? reasoningEffort = null,
        bool pauseAtBudget = false, bool resumeApproval = true,
        Func<string?>? takeSteering = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxToolRounds);
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("An AgentLoop instance can only run once.");

        var reason = AgentLoopEndReason.Interrupted;
        try
        {
            await using var stream = ExecuteLoopAsync(conversationId, runId, provider, model, messages, allowedTools,
                maxToolRounds, finishWithoutTools, stageId, checkpoint, price, ct, resume, approved, requiresApproval,
                reasoningEffort, pauseAtBudget, resumeApproval, takeSteering).GetAsyncEnumerator();
            while (true)
            {
                bool hasNext;
                try { hasNext = await stream.MoveNextAsync(); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    reason = AgentLoopEndReason.Cancelled;
                    throw;
                }
                catch (ToolRoundLimitException)
                {
                    reason = AgentLoopEndReason.ToolRoundLimit;
                    throw;
                }
                catch (Exception)
                {
                    reason = AgentLoopEndReason.Failed;
                    throw;
                }
                if (!hasNext)
                {
                    if (reason == AgentLoopEndReason.Interrupted)
                        reason = AgentLoopEndReason.Completed;
                    break;
                }
                if (stream.Current.Type == "run_paused")
                    reason = AgentLoopEndReason.ToolRoundLimit;
                if (stream.Current.Type == "context_limit")
                    reason = AgentLoopEndReason.ContextLimit;
                yield return stream.Current;
            }
        }
        finally
        {
            if ((reason is AgentLoopEndReason.Completed or AgentLoopEndReason.Interrupted) && Continuation is not null)
                reason = AgentLoopEndReason.ApprovalRequired;
            else if (reason == AgentLoopEndReason.Interrupted && ct.IsCancellationRequested)
                reason = AgentLoopEndReason.Cancelled;
            else if (reason == AgentLoopEndReason.Completed && finishWithoutTools && allowedTools.Count > 0 &&
                modelCalls[^1].Round >= maxToolRounds)
                reason = AgentLoopEndReason.ToolRoundLimit;
            Result = new(reason, Output);
        }
    }

    private async IAsyncEnumerable<AgentEvent> ExecuteLoopAsync(Guid conversationId, Guid runId, IModelProvider provider,
        AgentModel model, IReadOnlyList<AgentMessage> messages, IReadOnlyDictionary<string, AgentTool> allowedTools,
        int maxToolRounds, bool finishWithoutTools, string? stageId, Func<CancellationToken, Task>? checkpoint,
        Func<ModelCall, ModelCost?>? price, [EnumeratorCancellation] CancellationToken ct, ToolContinuation? resume,
        bool approved, Func<ToolCall, bool>? requiresApproval, string? reasoningEffort,
        bool pauseAtBudget, bool resumeApproval, Func<string?>? takeSteering)
    {
        checkpoint ??= _ => Task.CompletedTask;
        var context = (resume?.Context ?? messages).ToList();
        var originalCount = resume?.OriginalMessageCount ?? context.Count;
        var definitions = allowedTools.Values.Select(tool => tool.Definition).ToArray();
        var resumeRound = resume?.Round;
        Progress = resume;
        if (resume?.Pending.Count == 0) resume = null;
        for (var round = resumeRound ?? 0; ; round++)
        {
            ct.ThrowIfCancellationRequested();
            if (pauseAtBudget && definitions.Length > 0 && round >= maxToolRounds)
            {
                Progress = new(round, originalCount, context.ToArray(), []);
                yield return new AgentEvent("run_paused") { RunId = runId, StageId = stageId };
                yield break;
            }
            var first = executions.Count;
            var resumingPendingCalls = resume is not null;
            if (resume is not null)
            {
                executions.AddRange(resume.Pending);
                resume = null;
            }
            else
            {
                var steering = takeSteering?.Invoke();
                var repeated = steering is null && ToolProgress.RepeatedRound(context, originalCount);
                if (steering is not null) context.Add(new AgentMessage("user", steering));
                AgentMessage assistant;
                var roundTools = finishWithoutTools && round >= maxToolRounds ? [] : definitions;
                var systemIndex = context.FindIndex(message => message.Role == "system");
                var request = new ModelRequest(conversationId, systemIndex >= 0 ? context[systemIndex].Text : null,
                    context.Where((_, index) => index != systemIndex).ToArray(), roundTools)
                    { ReasoningEffort = reasoningEffort };
                var budget = (provider.ContextLimits ?? ModelContextLimits.Default).Measure(request);
                var modelCall = new ModelCall(Guid.NewGuid(), round, model.Provider, model.Name, DateTimeOffset.UtcNow)
                {
                    StageId = stageId,
                    ContextBudget = budget,
                    RepeatedToolRound = repeated,
                    ReplayedToolIds = context.Where(message => message.Role == "tool")
                        .Select(message => message.Call!.Id).ToArray()
                };
                if (budget.Exceeded)
                {
                    modelCalls.Add(modelCall with { Status = "context_limit", EndedAt = DateTimeOffset.UtcNow });
                    Progress = null;
                    yield return new AgentEvent("context_limit") { RunId = runId, StageId = stageId };
                    yield break;
                }
                if (steering is not null)
                {
                    Progress = new(round, originalCount, context.ToArray(), []);
                    yield return new AgentEvent("steering_applied", steering) { RunId = runId, StageId = stageId };
                }
                if (repeated)
                    yield return new AgentEvent("no_progress") { RunId = runId, StageId = stageId };
                using var modelSpan = AgentDiagnostics.Source.StartActivity("chat", System.Diagnostics.ActivityKind.Client);
                modelSpan?.SetTag("gen_ai.request.model", model.Name);
                modelCall = modelCall with { SpanId = modelSpan?.SpanId.ToString() };
                modelCalls.Add(modelCall);
                var finished = false;
                try
                {
                    await checkpoint(ct);
                    var deltas = Channel.CreateBounded<string>(new BoundedChannelOptions(16)
                    {
                        SingleReader = true,
                        SingleWriter = true
                    });
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    async Task<AgentMessage> CompleteAsync()
                    {
                        try
                        {
                            return await provider.CompleteAsync(request, delta => deltas.Writer.WriteAsync(delta, stop.Token),
                                stop.Token);
                        }
                        finally { deltas.Writer.TryComplete(); }
                    }

                    var completion = CompleteAsync();
                    var receivedText = false;
                    try
                    {
                        await foreach (var delta in deltas.Reader.ReadAllAsync(ct))
                        {
                            if (delta.Length == 0) continue;
                            receivedText = true;
                            modelCall = modelCall with
                            {
                                FirstOutputMs = modelCall.FirstOutputMs ??
                                    (DateTimeOffset.UtcNow - modelCall.StartedAt).TotalMilliseconds
                            };
                            yield return new AgentEvent("delta", delta) { RunId = runId, StageId = stageId };
                        }
                        assistant = await completion;
                    }
                    finally
                    {
                        if (!completion.IsCompleted) stop.Cancel();
                        // Observe the producer when enumeration ends before its result is consumed.
                        try { await completion; }
                        catch (Exception) { }
                    }
                    ct.ThrowIfCancellationRequested();
                    if (assistant.Role != "assistant")
                        throw new InvalidOperationException("The provider must return an assistant message.");
                    var metadata = assistant.ModelResponse;
                    modelCall = modelCall with
                    {
                        Usage = metadata?.Usage, ResponseModel = metadata?.ResponseModel,
                        UpstreamId = metadata?.UpstreamId, FinishReason = metadata?.FinishReason,
                        FirstOutputMs = metadata?.FirstOutputMs ?? modelCall.FirstOutputMs
                    };
                    if (!receivedText && assistant.Text.Length > 0)
                    {
                        yield return new AgentEvent("delta", assistant.Text) { RunId = runId, StageId = stageId };
                    }
                    finished = true;
                }
                finally
                {
                    modelCall = modelCall with
                    {
                        EndedAt = DateTimeOffset.UtcNow,
                        Status = finished ? "completed" : ct.IsCancellationRequested ? "cancelled" : "interrupted"
                    };
                    modelCalls[^1] = modelCall with { Cost = price?.Invoke(modelCall) };
                    modelSpan?.SetTag("gen_ai.response.model", modelCall.ResponseModel);
                    modelSpan?.SetTag("gen_ai.usage.input_tokens", modelCall.Usage?.Input);
                    modelSpan?.SetTag("gen_ai.usage.output_tokens", modelCall.Usage?.Output);
                    modelSpan?.SetTag("mingo.status", modelCall.Status);
                    modelSpan?.Stop();
                    AgentDiagnostics.Record(modelCall);
                }
                await checkpoint(ct);
                var calls = assistant.ToolCalls;
                if (calls.Count == 0)
                {
                    Progress = null;
                    response.Append(assistant.Text);
                    ToolMessages = context.Skip(originalCount).Where(message => message.Role != "user").ToArray();
                    break;
                }
                if (round >= maxToolRounds)
                    throw new ToolRoundLimitException();
                if (calls.Any(call => string.IsNullOrWhiteSpace(call.Id)) ||
                    calls.Select(call => call.Id).Distinct(StringComparer.Ordinal).Count() != calls.Count)
                    throw new InvalidOperationException("Provider returned invalid tool call IDs.");

                executions.AddRange(calls.Select(call => new ToolExecution(round, call, "pending") { SourceModelCallId = modelCall.Id, StageId = stageId }));
                context.Add(assistant with { ModelResponse = null });
                SaveToolProgress(round, first);
                await checkpoint(ct);
            }
            for (var index = first; index < executions.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var execution = executions[index];
                var decided = resumeApproval && resumingPendingCalls && index == first;
                if (execution.Status == "unknown")
                {
                    context.Add(new AgentMessage("tool",
                        "Outcome unknown after interruption. Do not repeat this call. Ask the user if further verification is needed.",
                        execution.Call) { ToolError = true });
                    SaveToolProgress(round, index + 1);
                    await checkpoint(ct);
                    continue;
                }
                if (!decided && allowedTools.ContainsKey(execution.Call.Name) &&
                    HasObjectArguments(execution.Call.Arguments) && requiresApproval?.Invoke(execution.Call) == true)
                {
                    Continuation = new(round, originalCount, context.ToArray(), executions.Skip(index).ToArray());
                    yield return new AgentEvent("approval_required") { RunId = runId, StageId = stageId, Execution = execution.ForPublicView() };
                    yield break;
                }

                if (decided && !approved)
                {
                    execution = execution with { Status = "denied", Result = "Tool execution denied.", EndedAt = DateTimeOffset.UtcNow };
                    executions[index] = execution;
                    context.Add(new AgentMessage("tool", execution.Result, execution.Call) { ToolError = true });
                    SaveToolProgress(round, index + 1);
                    await checkpoint(ct);
                    yield return new AgentEvent("tool") { RunId = runId, StageId = stageId, Execution = execution.ForPublicView() };
                    continue;
                }

                execution = execution with { Status = "running", StartedAt = DateTimeOffset.UtcNow };
                executions[index] = execution;
                SaveToolProgress(round, index);
                await checkpoint(ct);
                yield return new AgentEvent("tool_start") { RunId = runId, StageId = stageId, Execution = execution.ForPublicView() };
                using var toolSpan = AgentDiagnostics.Source.StartActivity("execute_tool");
                toolSpan?.SetTag("gen_ai.tool.name", execution.Call.Name);
                toolSpan?.SetTag("gen_ai.tool.call.id", execution.Call.Id);
                execution = (await ExecuteAsync(execution, allowedTools, ct)) with { EndedAt = DateTimeOffset.UtcNow };
                toolSpan?.SetTag("mingo.status", execution.Status);
                toolSpan?.Stop();
                AgentDiagnostics.Record(execution);
                executions[index] = execution;
                context.Add(new AgentMessage("tool", execution.Result!, execution.Call)
                {
                    ToolError = execution.Status == "failed"
                });
                SaveToolProgress(round, index + 1);
                await checkpoint(ct);
                yield return new AgentEvent("tool", execution.Call.Name + " · " + execution.Result)
                {
                    RunId = runId, StageId = stageId, Execution = execution.ForPublicView()
                };
            }
        }

        void SaveToolProgress(int round, int next)
        {
            var pending = executions.Skip(next).ToArray();
            Progress = new(pending.Length == 0 ? round + 1 : round, originalCount, context.ToArray(), pending);
        }

        if (response.Length == 0)
            throw new InvalidOperationException("The model returned no text.");
    }

    private sealed class ToolRoundLimitException() : InvalidOperationException("Tool round limit reached.");

    private static bool HasObjectArguments(string arguments)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(arguments);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object;
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    private static async ValueTask<ToolExecution> ExecuteAsync(ToolExecution execution,
        IReadOnlyDictionary<string, AgentTool> allowedTools, CancellationToken ct)
    {
        if (!allowedTools.TryGetValue(execution.Call.Name, out var tool))
            return execution with { Status = "failed", Result = "Tool is unavailable in this session." };

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(execution.Call.Arguments);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                return execution with { Status = "failed", Result = "Tool arguments must be a JSON object." };
            ct.ThrowIfCancellationRequested();
            var output = await tool.Execute(document.RootElement, ct);
            return execution with { Status = "completed", Result = output };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            return execution with { Status = "failed", Result = exception.Message };
        }
    }

}

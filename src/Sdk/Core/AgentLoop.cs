using System.Runtime.CompilerServices;
using System.Text;

namespace MinGo.Agents.Core;

public sealed class AgentLoop(IModelProvider provider, AgentModel model)
{
    private int started;
    private readonly List<ModelCall> modelCalls = [];
    private readonly List<ToolExecution> executions = [];
    private readonly StringBuilder response = new();

    private IReadOnlyList<AgentMessage> toolMessages = [];
    private ToolContinuation? continuation;
    private ToolContinuation? progress;
    private AgentLoopResult? result;

    /// <summary>A stable snapshot; subsequent execution never mutates a previously returned value.</summary>
    public AgentLoopSnapshot Snapshot => new(response.ToString(),
        Array.AsReadOnly(modelCalls.Select(call => call with
        {
            ReplayedToolIds = Array.AsReadOnly(call.ReplayedToolIds.ToArray())
        }).ToArray()),
        Array.AsReadOnly(executions.ToArray()), FreezeMessages(toolMessages),
        Freeze(progress), Freeze(continuation), result);

    private static IReadOnlyList<AgentMessage> FreezeMessages(IReadOnlyList<AgentMessage> messages) =>
        Array.AsReadOnly(messages.Select(message => message with
        {
            Attachments = Array.AsReadOnly(message.Attachments.ToArray()),
            Calls = message.Calls is { } calls ? Array.AsReadOnly(calls.ToArray()) : null
        }).ToArray());

    private static ToolContinuation? Freeze(ToolContinuation? value) => value is null ? null : value with
    {
        Context = FreezeMessages(value.Context),
        Pending = Array.AsReadOnly(value.Pending.ToArray())
    };

    /// <summary>Streams the execution of a single loop.</summary>
    /// <remarks>
    /// The tool budget counts model rounds that request tools. Multiple calls in one round share that round.
    /// With tool-free finishing enabled, the last model request may supply a final answer after the budget is spent.
    /// Failures still propagate through enumeration, and <see cref="Snapshot"/> records the outcome.
    /// </remarks>
    public async IAsyncEnumerable<AgentLoopEvent> RunAsync(AgentLoopInput input,
        AgentLoopOptions? options = null, AgentLoopActions? actions = null, AgentLoopResume? resume = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        input = input with
        {
            Messages = FreezeMessages(input.Messages),
            Tools = new System.Collections.ObjectModel.ReadOnlyDictionary<string, AgentTool>(
                input.Tools.ToDictionary(entry => entry.Key, entry => entry.Value with
                {
                    Definition = entry.Value.Definition with { Parameters = entry.Value.Definition.Parameters.Clone() }
                }, StringComparer.Ordinal))
        };
        resume = resume is null ? null : resume with { Continuation = Freeze(resume.Continuation)! };
        options ??= new();
        actions ??= new();
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxToolRounds);
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("An AgentLoop instance can only run once.");

        var reason = AgentLoopEndReason.Interrupted;
        try
        {
            await using var stream = ExecuteLoopAsync(input, options, actions, resume, ct).GetAsyncEnumerator();
            while (true)
            {
                bool hasNext;
                var dispatchLimit = false;
                try { hasNext = await stream.MoveNextAsync(); }
                catch (ContextLimitException)
                {
                    reason = AgentLoopEndReason.ContextLimit;
                    progress = null;
                    hasNext = false;
                    dispatchLimit = true;
                }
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
                if (dispatchLimit) yield return new AgentLoopEvent("context_limit");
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
            if ((reason is AgentLoopEndReason.Completed or AgentLoopEndReason.Interrupted) && continuation is not null)
                reason = AgentLoopEndReason.ApprovalRequired;
            else if (reason == AgentLoopEndReason.Interrupted && ct.IsCancellationRequested)
                reason = AgentLoopEndReason.Cancelled;
            else if (reason == AgentLoopEndReason.Completed && options.FinishWithoutTools && input.Tools.Count > 0 &&
                modelCalls.Count > 0 && modelCalls[^1].Round >= options.MaxToolRounds)
                reason = AgentLoopEndReason.ToolRoundLimit;
            result = new(reason, response.ToString());
        }
    }

    private async IAsyncEnumerable<AgentLoopEvent> ExecuteLoopAsync(AgentLoopInput input,
        AgentLoopOptions options, AgentLoopActions actions, AgentLoopResume? restoration,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var resume = restoration?.Continuation;
        Task Checkpoint(CancellationToken token) => actions.Checkpoint?.Invoke(Snapshot, token) ?? Task.CompletedTask;
        var allowedTools = input.Tools;
        if (allowedTools.Any(entry => entry.Key != entry.Value.Definition.Name))
            throw new ArgumentException("Tool registration keys must match their definitions.", nameof(input));
        var context = (resume?.Context ?? input.Messages).ToList();
        var originalCount = resume?.OriginalMessageCount ?? context.Count;
        if (allowedTools.Count > 0)
        {
            var expanded = allowedTools.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
            if (expanded.ContainsKey(ToolResultReader.Name))
                throw new ArgumentException("read_tool_result is reserved for the runtime.");
            expanded.Add(ToolResultReader.Name, ToolResultReader.Create(() => context));
            allowedTools = expanded;
        }
        var definitions = input.Tools.Values.Select(tool => tool.Definition).ToArray();
        var resumeRound = resume?.Round;
        progress = resume;
        if (resume?.Pending.Count == 0) resume = null;
        for (var round = resumeRound ?? 0; ; round++)
        {
            ct.ThrowIfCancellationRequested();
            if (options.PauseAtBudget && definitions.Length > 0 && round >= options.MaxToolRounds)
            {
                progress = new(round, originalCount, context.ToArray(), []);
                yield return new AgentLoopEvent("run_paused");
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
                var steering = actions.TakeSteering?.Invoke();
                var repeated = steering is null && ToolProgress.RepeatedRound(context, originalCount);
                if (steering is not null) context.Add(new AgentMessage("user", steering));
                AgentMessage assistant;
                var availableDefinitions = context.Any(m => m.Role == "tool" && m.Text.Length > ToolResultReader.PageSize && m.Call?.Name != ToolResultReader.Name)
                    && allowedTools.TryGetValue(ToolResultReader.Name, out var reader)
                    ? definitions.Append(reader.Definition).ToArray() : definitions;
                var roundTools = options.FinishWithoutTools && round >= options.MaxToolRounds ? [] : availableDefinitions;
                var systemIndex = context.FindIndex(message => message.Role == "system");
                var request = new ModelRequest(input.SessionId, systemIndex >= 0 ? context[systemIndex].Text : null,
                    context.Where((_, index) => index != systemIndex).ToArray(), roundTools)
                    { ReasoningEffort = options.ReasoningEffort };
                var limits = ModelContextLimits.Resolve(options.ContextLimits, provider.ContextLimits);
                var currentStart = options.CurrentTurnStartIndex ?? context.Take(originalCount).Select((m, i) => (m, i))
                    .Where(x => x.m.Role == "user").Select(x => x.i).DefaultIfEmpty(0).Last();
                var projected = ContextProjector.Project(request, limits,
                    currentStart - (systemIndex >= 0 && systemIndex < currentStart ? 1 : 0), options.AllowHistoryTrimming);
                request = projected.Request with { MaxOutputTokens = limits.ReservedOutputTokens };
                var budget = projected.Diagnostics.After;
                var modelCall = new ModelCall(Guid.NewGuid(), round, model.Provider, model.Name, DateTimeOffset.UtcNow)
                {
                    ContextBudget = budget,
                    ContextProjection = projected.Diagnostics,
                    RepeatedToolRound = repeated,
                    ReplayedToolIds = context.Where(message => message.Role == "tool")
                        .Select(message => message.Call!.Id).ToArray()
                };
                if (budget.Exceeded)
                {
                    modelCalls.Add(modelCall with { Status = "context_limit", EndedAt = DateTimeOffset.UtcNow });
                    progress = null;
                    yield return new AgentLoopEvent("context_limit");
                    yield break;
                }
                if (steering is not null)
                {
                    progress = new(round, originalCount, context.ToArray(), []);
                    yield return new AgentLoopEvent("steering_applied", steering);
                }
                if (repeated)
                    yield return new AgentLoopEvent("no_progress");
                using var modelSpan = AgentDiagnostics.Source.StartActivity("chat", System.Diagnostics.ActivityKind.Client);
                modelSpan?.SetTag("gen_ai.request.model", model.Name);
                modelCall = modelCall with { SpanId = modelSpan?.SpanId.ToString() };
                modelCalls.Add(modelCall);
                var finished = false;
                try
                {
                    await Checkpoint(ct);
                    var dispatch = new PreparedModelProvider(provider, finalRequest =>
                    {
                        var final = ContextProjector.Project(finalRequest, limits, 0);
                        var diagnostics = final.Diagnostics with
                        {
                            Before = projected.Diagnostics.Before,
                            Messages = Array.AsReadOnly(projected.Diagnostics.Messages.Where(m => m.Removed)
                                .Concat(final.Diagnostics.Messages).ToArray())
                        };
                        modelCall = modelCall with
                        {
                            ContextBudget = diagnostics.After,
                            ContextProjection = diagnostics,
                            ReplayedToolIds = final.Request.Messages.Where(m => m.Role == "tool").Select(m => m.Call!.Id).ToArray()
                        };
                        if (diagnostics.After.Exceeded)
                        {
                            modelCall = modelCall with { Status = "context_limit" };
                            throw new ContextLimitException();
                        }
                        return final.Request with { MaxOutputTokens = limits.ReservedOutputTokens };
                    });
                    await using var stream = new ModelResponseStream(dispatch, request, ct);
                    var receivedText = false;
                    await foreach (var delta in stream.ReadAsync(ct))
                    {
                        if (delta.Length == 0) continue;
                        receivedText = true;
                        modelCall = modelCall with
                        {
                            FirstOutputMs = modelCall.FirstOutputMs ??
                                (DateTimeOffset.UtcNow - modelCall.StartedAt).TotalMilliseconds
                        };
                        yield return new AgentLoopEvent("delta", delta);
                    }
                    assistant = await stream.Completion;
                    assistant = assistant with { Calls = assistant.Calls is { } responseCalls ? Array.AsReadOnly(responseCalls.ToArray()) : null };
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
                        yield return new AgentLoopEvent("delta", assistant.Text);
                    }
                    finished = true;
                }
                finally
                {
                    modelCall = modelCall with
                    {
                        EndedAt = DateTimeOffset.UtcNow,
                        Status = modelCall.Status == "context_limit" ? "context_limit" : finished ? "completed" : ct.IsCancellationRequested ? "cancelled" : "interrupted"
                    };
                    modelCalls[^1] = modelCall;
                    modelSpan?.SetTag("gen_ai.response.model", modelCall.ResponseModel);
                    modelSpan?.SetTag("gen_ai.usage.input_tokens", modelCall.Usage?.Input);
                    modelSpan?.SetTag("gen_ai.usage.output_tokens", modelCall.Usage?.Output);
                    modelSpan?.SetTag("mingo.status", modelCall.Status);
                    modelSpan?.Stop();
                    AgentDiagnostics.Record(modelCall);
                }
                await Checkpoint(ct);
                var calls = assistant.ToolCalls;
                if (calls.Count == 0)
                {
                    progress = null;
                    response.Append(assistant.Text);
                    toolMessages = context.Skip(originalCount).Where(message => message.Role != "user").ToArray();
                    break;
                }
                if (round >= options.MaxToolRounds)
                    throw new ToolRoundLimitException();
                if (calls.Any(call => string.IsNullOrWhiteSpace(call.Id)) ||
                    calls.Select(call => call.Id).Distinct(StringComparer.Ordinal).Count() != calls.Count)
                    throw new InvalidOperationException("Provider returned invalid tool call IDs.");

                executions.AddRange(calls.Select(call => new ToolExecution(round, call, "pending") { SourceModelCallId = modelCall.Id }));
                context.Add(assistant with { ModelResponse = null });
                SaveToolProgress(round, first);
                await Checkpoint(ct);
            }
            for (var index = first; index < executions.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var execution = executions[index];
                var decided = restoration?.Approved is not null && resumingPendingCalls && index == first;
                if (execution.Status == "unknown")
                {
                    context.Add(new AgentMessage("tool",
                        "Outcome unknown after interruption. Do not repeat this call. Ask the user if further verification is needed.",
                        execution.Call) { ToolError = true });
                    SaveToolProgress(round, index + 1);
                    await Checkpoint(ct);
                    continue;
                }
                if (!decided && allowedTools.ContainsKey(execution.Call.Name) &&
                    HasObjectArguments(execution.Call.Arguments) && actions.RequiresApproval?.Invoke(execution.Call) == true)
                {
                    continuation = new(round, originalCount, context.ToArray(), executions.Skip(index).ToArray());
                    yield return new AgentLoopEvent("approval_required") { Execution = execution.ForPublicView() };
                    yield break;
                }

                if (decided && restoration?.Approved != true)
                {
                    execution = execution with { Status = "denied", Result = "Tool execution denied.", EndedAt = DateTimeOffset.UtcNow };
                    executions[index] = execution;
                    context.Add(new AgentMessage("tool", execution.Result, execution.Call) { ToolError = true });
                    SaveToolProgress(round, index + 1);
                    await Checkpoint(ct);
                    yield return new AgentLoopEvent("tool") { Execution = execution.ForPublicView() };
                    continue;
                }

                execution = execution with { Status = "running", StartedAt = DateTimeOffset.UtcNow };
                executions[index] = execution;
                SaveToolProgress(round, index);
                await Checkpoint(ct);
                yield return new AgentLoopEvent("tool_start") { Execution = execution.ForPublicView() };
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
                    ResultReference = Guid.NewGuid().ToString("N"),
                    ToolError = execution.Status == "failed"
                });
                SaveToolProgress(round, index + 1);
                await Checkpoint(ct);
                yield return new AgentLoopEvent("tool", execution.Call.Name + " · " + execution.Result)
                {
                    Execution = execution.ForPublicView()
                };
            }
        }

        void SaveToolProgress(int round, int next)
        {
            var pending = executions.Skip(next).ToArray();
            progress = new(pending.Length == 0 ? round + 1 : round, originalCount, context.ToArray(), pending);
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

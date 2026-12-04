using System.Runtime.CompilerServices;
using System.Text;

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
    public string Output => response.ToString();

    public async IAsyncEnumerable<AgentEvent> RunAsync(Guid conversationId, Guid runId, IModelProvider provider,
        AgentModel model, IReadOnlyList<AgentMessage> messages, IReadOnlyDictionary<string, AgentTool> allowedTools,
        int maxToolRounds = 3, bool finishWithoutTools = true, string? stageId = null,
        Func<CancellationToken, Task>? checkpoint = null, Func<ModelCall, ModelCost?>? price = null,
        [EnumeratorCancellation] CancellationToken ct = default, ToolContinuation? resume = null,
        bool approved = false, Func<ToolCall, bool>? requiresApproval = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxToolRounds);
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("An AgentLoop instance can only run once.");
        checkpoint ??= _ => Task.CompletedTask;
        var context = (resume?.Context ?? messages).ToList();
        var originalCount = resume?.OriginalMessageCount ?? context.Count;
        var definitions = allowedTools.Values.Select(tool => tool.Definition).ToArray();
        var resumeRound = resume?.Round;
        for (var round = resumeRound ?? 0; ; round++)
        {

            var first = executions.Count;
            if (resume is not null)
            {
                executions.AddRange(resume.Pending);
                resume = null;
            }
            else
            {
                var calls = new List<ToolCall>();
                var step = new System.Text.StringBuilder();
                var roundTools = finishWithoutTools && round >= maxToolRounds ? [] : definitions;
                using var modelSpan = AgentDiagnostics.Source.StartActivity("chat", System.Diagnostics.ActivityKind.Client);
                modelSpan?.SetTag("gen_ai.request.model", model.Name);
                var modelCall = new ModelCall(Guid.NewGuid(), round, model.Provider, model.Name, DateTimeOffset.UtcNow)
                {
                    StageId = stageId,
                    SpanId = modelSpan?.SpanId.ToString(),
                    ReplayedToolIds = context.Where(message => message.Role == "tool")
                        .Select(message => message.Call!.Id).ToArray()
                };
                modelCalls.Add(modelCall);
                var finished = false;
                try
                {
                    await checkpoint(ct);
                    await foreach (var update in provider.GenerateAsync(conversationId, model.Name, context.ToArray(), roundTools, ct).WithCancellation(ct))
                    {
                        modelCall = modelCall with
                        {
                            Usage = update.Usage is null ? modelCall.Usage :
                                modelCall.Usage is null ? update.Usage : update.Usage.Merge(modelCall.Usage),
                            ResponseModel = update.ResponseModel ?? modelCall.ResponseModel,
                            UpstreamId = update.UpstreamId ?? modelCall.UpstreamId
                        };
                        if (modelCall.FirstOutputMs is null && (update.Text is { Length: > 0 } || update.Tool is not null))
                            modelCall = modelCall with { FirstOutputMs = (DateTimeOffset.UtcNow - modelCall.StartedAt).TotalMilliseconds };
                        if (update.Text is { Length: > 0 } delta)
                        {
                            step.Append(delta);

                            yield return new AgentEvent("delta", delta) { RunId = runId, StageId = stageId };
                        }
                        if (update.Tool is not null) calls.Add(update.Tool);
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
                if (calls.Count == 0)
                {
                    response.Append(step);
                    ToolMessages = context.Skip(originalCount).ToArray();
                    break;
                }
                if (round >= maxToolRounds)
                    throw new InvalidOperationException("Tool round limit reached.");
                if (calls.Any(call => string.IsNullOrWhiteSpace(call.Id)) ||
                    calls.Select(call => call.Id).Distinct(StringComparer.Ordinal).Count() != calls.Count)
                    throw new InvalidOperationException("Provider returned invalid tool call IDs.");

                executions.AddRange(calls.Select(call => new ToolExecution(round, call, "pending") { SourceModelCallId = modelCall.Id, StageId = stageId }));
                await checkpoint(ct);
                context.Add(new AgentMessage("assistant", step.ToString(), calls[0]) { Calls = calls.ToArray() });
            }
            for (var index = first; index < executions.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var execution = executions[index];
                var decided = round == resumeRound && index == 0;
                if (!decided && allowedTools.ContainsKey(execution.Call.Name) &&
                    HasObjectArguments(execution.Call.Arguments) && requiresApproval?.Invoke(execution.Call) == true)
                {
                    Continuation = new(round, originalCount, context.ToArray(), executions.Skip(index).ToArray());
                    yield return new AgentEvent("approval_required") { RunId = runId, StageId = stageId, Execution = execution };
                    yield break;
                }

                if (decided && !approved)
                {
                    execution = execution with { Status = "denied", Result = "Tool execution denied.", EndedAt = DateTimeOffset.UtcNow };
                    executions[index] = execution;
                    context.Add(new AgentMessage("tool", execution.Result, execution.Call) { ToolError = true });
                    await checkpoint(ct);
                    yield return new AgentEvent("tool") { RunId = runId, StageId = stageId, Execution = execution };
                    continue;
                }

                execution = execution with { Status = "running", StartedAt = DateTimeOffset.UtcNow };
                executions[index] = execution;
                await checkpoint(ct);
                yield return new AgentEvent("tool_start") { RunId = runId, StageId = stageId, Execution = execution };
                using var toolSpan = AgentDiagnostics.Source.StartActivity("execute_tool");
                toolSpan?.SetTag("gen_ai.tool.name", execution.Call.Name);
                toolSpan?.SetTag("gen_ai.tool.call.id", execution.Call.Id);
                execution = (await ExecuteAsync(execution, allowedTools, ct)) with { EndedAt = DateTimeOffset.UtcNow };
                toolSpan?.SetTag("mingo.status", execution.Status);
                toolSpan?.Stop();
                AgentDiagnostics.Record(execution);
                executions[index] = execution;
                await checkpoint(ct);
                context.Add(new AgentMessage("tool", execution.Result!, execution.Call)
                {
                    ToolError = execution.Status == "failed"
                });
                yield return new AgentEvent("tool", execution.Call.Name + " · " + execution.Result)
                {
                    RunId = runId, StageId = stageId, Execution = execution
                };
            }
        }

        if (response.Length == 0)
            throw new InvalidOperationException("The model returned no text.");
    }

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
        catch (System.Text.Json.JsonException)
        {
            return execution with { Status = "failed", Result = "Invalid tool arguments." };
        }
        catch (Exception)
        {
            return execution with { Status = "failed", Result = "Tool execution failed." };
        }
    }

}

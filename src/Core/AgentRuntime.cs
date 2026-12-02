using System.Runtime.CompilerServices;

namespace MinGo.Agents.Core;

public sealed class AgentRuntime(ISessionStore store, IEnumerable<IModelProvider> providers,
    IEnumerable<AgentModel> models, TurnAdmission? admission = null, IEnumerable<AgentTool>? tools = null, Func<ModelCall, ModelCost?>? price = null)
{
    private readonly Dictionary<string, AgentTool> toolRegistry = (tools ?? [AgentTool.UtcTime])
        .ToDictionary(tool => tool.Definition.Name, StringComparer.Ordinal);

    private volatile AgentModelCatalog catalog = new(providers, models);
    public void SetModelCatalog(AgentModelCatalog next) => catalog = next;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> active = new();

    public AgentModel[] Models => catalog.Models.Values.ToArray();

    public AgentToolDefinition[] ListTools() => toolRegistry.Values.Select(tool => tool.Definition)
        .OrderBy(tool => tool.Name, StringComparer.Ordinal).ToArray();

    public Task<AgentSession[]> ListAsync(CancellationToken ct = default) => store.ListAsync(ct);
    public Task<AgentSession?> GetAsync(Guid id, CancellationToken ct = default) => store.GetAsync(id, ct);

    public async Task<AgentSession> CreateAsync(string modelId, string? title = null, CancellationToken ct = default)
    {
        if (!catalog.Models.ContainsKey(modelId))
            throw new ArgumentException("Unknown model.");

        var session = new AgentSession(Guid.NewGuid(), string.IsNullOrWhiteSpace(title) ? "新会话" : title.Trim(),
            modelId, DateTimeOffset.UtcNow, []);
        await store.SaveAsync(session, ct);
        return session;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        Enter(id);
        try { return await store.DeleteAsync(id, ct); }
        finally { active.TryRemove(id, out _); }
    }

    public async Task<AgentSession?> RenameAsync(Guid id, string title, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        Enter(id);
        try
        {
            var session = await store.GetAsync(id, ct);
            if (session is null) return null;
            session = session with { Title = title.Trim(), UpdatedAt = DateTimeOffset.UtcNow };
            await store.SaveAsync(session, ct);
            return session;
        }
        finally { active.TryRemove(id, out _); }
    }

    public IAsyncEnumerable<AgentEvent> RunAsync(Guid id, string prompt, CancellationToken ct = default) =>
        RunAsync(id, prompt, null, ct);

    public async IAsyncEnumerable<AgentEvent> RunAsync(Guid id, string prompt, string? taskId,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        Enter(id);
        string? admittedProvider = null;
        AgentSession? session = null;
        AgentRun? run = null;
        using var trace = AgentDiagnostics.Source.StartActivity("invoke_agent");
        trace?.SetTag("gen_ai.conversation.id", id.ToString());
        var modelCalls = new List<ModelCall>();
        var executions = new List<ToolExecution>();
        var response = new System.Text.StringBuilder();
        var saved = false;
        try
        {
            session = await store.GetAsync(id, ct) ?? throw new KeyNotFoundException();
            var current = catalog;
            if (!current.Models.TryGetValue(session.ModelId, out var model))
                throw new InvalidOperationException("The session model is no longer configured.");
            var provider = current.Providers[model.Provider];
            ct.ThrowIfCancellationRequested();
            admission?.Enter(model.Provider);
            admittedProvider = model.Provider;
            var history = session.Messages.ToList();
            history.Add(new AgentMessage("user", prompt.Trim()));
            var definitions = toolRegistry.Values.Select(tool => tool.Definition).ToArray();
            run = new AgentRun(Guid.NewGuid(), model.Id, prompt.Trim(), DateTimeOffset.UtcNow, "running", [])
            {
                TaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim(),
                TraceId = trace?.TraceId.ToString()
            };
            await SaveRunAsync(session, run, ct);
            yield return new AgentEvent("run_start") { RunId = run.Id };
            var context = history.ToList();
            for (var round = 0; ; round++)
            {
                if (round == 4)
                    throw new InvalidOperationException("Tool round limit reached.");

                var calls = new List<ToolCall>();
                var step = new System.Text.StringBuilder();
                using var modelSpan = AgentDiagnostics.Source.StartActivity("chat", System.Diagnostics.ActivityKind.Client);
                modelSpan?.SetTag("gen_ai.request.model", model.Name);
                var modelCall = new ModelCall(Guid.NewGuid(), round, model.Provider, model.Name, DateTimeOffset.UtcNow)
                {
                    SpanId = modelSpan?.SpanId.ToString(),
                    ReplayedToolIds = context.Where(message => message.Role == "tool")
                        .Select(message => message.Call!.Id).ToArray()
                };
                modelCalls.Add(modelCall);
                await SaveRunAsync(session, run with { ModelCalls = modelCalls.ToArray(), Tools = executions.ToArray() }, ct);
                var finished = false;
                try
                {
                    await foreach (var update in provider.GenerateAsync(id, model.Name, context.ToArray(), definitions, ct).WithCancellation(ct))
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
                            response.Append(delta);
                            yield return new AgentEvent("delta", delta) { RunId = run.Id };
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
                run = run with { ModelCalls = modelCalls.ToArray() };
                await SaveRunAsync(session, run with { Tools = executions.ToArray() }, ct);
                if (calls.Count == 0) break;
                if (calls.Any(call => string.IsNullOrWhiteSpace(call.Id)) ||
                    calls.Select(call => call.Id).Distinct(StringComparer.Ordinal).Count() != calls.Count)
                    throw new InvalidOperationException("Provider returned invalid tool call IDs.");

                var first = executions.Count;
                executions.AddRange(calls.Select(call => new ToolExecution(round, call, "pending") { SourceModelCallId = modelCall.Id }));
                await SaveRunAsync(session, run with { Tools = executions.ToArray() }, ct);
                context.Add(new AgentMessage("assistant", step.ToString(), calls[0]) { Calls = calls.ToArray() });
                for (var index = first; index < executions.Count; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    var execution = executions[index] with { Status = "running", StartedAt = DateTimeOffset.UtcNow };
                    executions[index] = execution;
                    await SaveRunAsync(session, run with { Tools = executions.ToArray() }, ct);
                    yield return new AgentEvent("tool_start") { RunId = run.Id, Execution = execution };
                    using var toolSpan = AgentDiagnostics.Source.StartActivity("execute_tool");
                    toolSpan?.SetTag("gen_ai.tool.name", execution.Call.Name);
                    toolSpan?.SetTag("gen_ai.tool.call.id", execution.Call.Id);
                    execution = (await ExecuteAsync(execution, ct)) with { EndedAt = DateTimeOffset.UtcNow };
                    toolSpan?.SetTag("mingo.status", execution.Status);
                    toolSpan?.Stop();
                    AgentDiagnostics.Record(execution);
                    executions[index] = execution;
                    await SaveRunAsync(session, run with { Tools = executions.ToArray() }, ct);
                    context.Add(new AgentMessage("tool", execution.Result!, execution.Call)
                    {
                        ToolError = execution.Status == "failed"
                    });
                    yield return new AgentEvent("tool", execution.Call.Name + " · " + execution.Result)
                    {
                        RunId = run.Id, Execution = execution
                    };
                }
            }

            if (response.Length == 0)
                throw new InvalidOperationException("The model returned no text.");
            history.Add(new AgentMessage("assistant", response.ToString()));
            await SaveRunAsync(session with { Messages = history.ToArray() }, run with
            {
                Status = "completed", Tools = executions.ToArray(), Output = response.ToString(),
                AssistantMessageIndex = history.Count - 1,
                EndedAt = DateTimeOffset.UtcNow
            }, ct);
            saved = true;
            admission?.Exit(admittedProvider);
            admittedProvider = null;
            yield return new AgentEvent("done") { RunId = run.Id };
        }
        finally
        {
            try
            {
                if (!saved && run is not null && session is not null)
                {
                    var tools = executions.Select(execution => execution.Status switch
                    {
                        "running" => execution with { Status = "unknown" },
                        "pending" => execution with { Status = "skipped" },
                        _ => execution
                    }).ToArray();
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await SaveRunAsync(session, run with
                    {
                        Status = ct.IsCancellationRequested ? "cancelled" : "interrupted",
                        Tools = tools, ModelCalls = modelCalls.ToArray(), Output = response.ToString(), EndedAt = DateTimeOffset.UtcNow
                    }, cleanup.Token);
                }
            }
            finally
            {
                if (admittedProvider is not null) admission?.Exit(admittedProvider);
                active.TryRemove(id, out _);
            }
        }
    }

    private Task SaveRunAsync(AgentSession session, AgentRun run, CancellationToken ct) =>
        store.SaveAsync(session with { Runs = [.. session.Runs, run], UpdatedAt = DateTimeOffset.UtcNow }, ct);

    private async ValueTask<ToolExecution> ExecuteAsync(ToolExecution execution, CancellationToken ct)
    {
        if (!toolRegistry.TryGetValue(execution.Call.Name, out var tool))
            return execution with { Status = "failed", Result = "Unknown tool." };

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

    private void Enter(Guid id)
    {
        if (!active.TryAdd(id, 0)) throw new SessionBusyException();
    }
}

public sealed class SessionBusyException : Exception
{
    public SessionBusyException() : base("This session already has an active operation.") { }
}

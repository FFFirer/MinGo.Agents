using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

internal sealed class HarnessPipeline(RunMiddleware[] runs, ModelMiddleware[] models, ToolMiddleware[] tools,
    IToolAuthorizer[]? authorizers = null, IToolResultProjector[]? projectors = null,
    ITextFilter[]? filters = null, IHarnessObserver[]? observers = null, Action<string>? diagnostic = null)
{
    internal async ValueTask<ToolAuthorization> AuthorizeAsync(ToolInvocation invocation,
        Func<ToolCall, bool>? legacy, CancellationToken ct)
    {
        var outcome = ToolAuthorization.Allow;
        foreach (var authorizer in authorizers ?? [])
        {
            ct.ThrowIfCancellationRequested();
            var decision = await authorizer.AuthorizeAsync(invocation, ct);
            if (!Enum.IsDefined(decision)) throw new HarnessPolicyException("invalid_authorization");
            if (decision == ToolAuthorization.Deny) outcome = ToolAuthorization.Deny;
            else if (decision == ToolAuthorization.RequireApproval && outcome != ToolAuthorization.Deny) outcome = decision;
        }
        if (outcome != ToolAuthorization.Deny && legacy?.Invoke(invocation.Call) == true) outcome = ToolAuthorization.RequireApproval;
        return outcome;
    }

    internal async ValueTask<ToolResult> ProjectAsync(ToolInvocation invocation, ToolResult result, CancellationToken ct)
    {
        foreach (var projector in projectors ?? [])
        {
            ct.ThrowIfCancellationRequested();
            try { result = await projector.ProjectAsync(invocation, result, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { throw new HarnessPolicyException("tool_projection"); }
            if (result?.Content is null) throw new HarnessPolicyException("invalid_tool_projection");
        }
        return result;
    }

    internal async Task ObserveAsync(AgentEvent item, CancellationToken ct)
    {
        foreach (var observer in observers ?? [])
        {
            try { await observer.ObserveAsync(PublicEvent(item), ct); }
            catch (Exception)
            {
                try { diagnostic?.Invoke("observer_failed"); } catch { /* Diagnostics cannot interrupt execution. */ }
            }
        }
    }
    internal static AgentEvent PublicEvent(AgentEvent item) => item with
    {
        Execution = item.Execution?.ForPublicView(),
        ContextOperation = item.ContextOperation is { } operation ? operation with
        {
            Calls = Array.AsReadOnly(operation.Calls.Select(call => call with
            {
                ReplayedToolIds = Array.AsReadOnly(call.ReplayedToolIds.ToArray()),
                ContextProjection = call.ContextProjection is { } projection ? projection with
                { Messages = Array.AsReadOnly(projection.Messages.ToArray()) } : null
            }).ToArray())
        } : null
    };
    public async IAsyncEnumerable<AgentEvent> Run(HarnessRunRequest request,
        Func<CancellationToken, IAsyncEnumerable<AgentEvent>> execute,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var middleware in runs.Reverse())
        {
            var next = execute;
            execute = token => MiddlewareInvocation.Stream<AgentEvent>(
                (guarded, cancellation) => middleware(request, guarded, cancellation), next, token);
        }
        await foreach (var item in execute(ct).WithCancellation(ct))
            yield return item;
    }

    public IModelProvider Wrap(IModelProvider provider)
    {
        var wrapped = models.Length == 0 ? provider : new ModelPipeline(provider, models);
        return filters is { Length: > 0 } ? new FilteredModelProvider(wrapped, filters) : wrapped;
    }

    public AgentTool Wrap(AgentTool tool)
    {
        var execute = tool.Execute;
        foreach (var middleware in tools.Reverse())
        {
            var next = execute;
            execute = (arguments, ct) => new(MiddlewareInvocation.CallAsync(arguments, ct,
                (value, guarded, token) => middleware(tool.Definition, value,
                    (input, cancellation) => new(guarded(input, cancellation)), token).AsTask(),
                (value, token) => next(value, token).AsTask()));
        }
        return tool with { Execute = execute };
    }

    private sealed class ModelPipeline(IModelProvider provider, ModelMiddleware[] middleware) : IPreparedModelProvider
    {
        public ModelContextLimits? ContextLimits => provider.ContextLimits;
        public IReadOnlyList<string> InputModalities => provider.InputModalities;
        public ModelProviderCapabilities Capabilities => provider.Capabilities;

        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta, CancellationToken ct)
            => CompletePreparedAsync(request, onDelta, input => input, ct);

        public Task<AgentMessage> CompletePreparedAsync(ModelRequest request, Func<string, ValueTask>? onDelta,
            Func<ModelRequest, ModelRequest> prepare, CancellationToken ct)
        {
            ModelNext execute = (input, output, token) => provider is IPreparedModelProvider pipeline
                ? pipeline.CompletePreparedAsync(input, output, prepare, token)
                : provider.CompleteAsync(prepare(input), output, token);
            foreach (var layer in middleware.Reverse())
            {
                var next = execute;
                execute = (input, output, token) => MiddlewareInvocation.CallAsync((input, output), token,
                    (value, guarded, cancellation) => layer(value.input, value.output,
                        (request, onDelta, ct) => guarded((request, onDelta), ct), cancellation),
                    (value, cancellation) => next(value.input, value.output, cancellation));
            }
            return execute(request, onDelta, ct);
        }
    }
}

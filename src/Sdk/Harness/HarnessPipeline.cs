using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

internal sealed class HarnessPipeline(RunMiddleware[] runs, ModelMiddleware[] models, ToolMiddleware[] tools)
{
    public async IAsyncEnumerable<AgentEvent> Run(HarnessRunRequest request,
        Func<CancellationToken, IAsyncEnumerable<AgentEvent>> execute,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var middleware in runs.Reverse())
        {
            var next = execute;
            execute = token => middleware(request, next, token);
        }
        await foreach (var item in execute(ct).WithCancellation(ct))
            yield return item;
    }

    public IModelProvider Wrap(IModelProvider provider) => models.Length == 0 ? provider : new ModelPipeline(provider, models);

    public AgentTool Wrap(AgentTool tool)
    {
        var execute = tool.Execute;
        foreach (var middleware in tools.Reverse())
        {
            var next = execute;
            execute = (arguments, ct) => middleware(tool.Definition, arguments, next, ct);
        }
        return tool with { Execute = execute };
    }

    private sealed class ModelPipeline(IModelProvider provider, ModelMiddleware[] middleware) : IPreparedModelProvider
    {
        public ModelContextLimits? ContextLimits => provider.ContextLimits;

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
                execute = (input, output, token) => layer(input, output, next, token);
            }
            return execute(request, onDelta, ct);
        }
    }
}

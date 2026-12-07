using System.Text.Json;
using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

public interface IHarnessModule
{
    void Configure(HarnessBuilder builder);
}

public sealed record HarnessRunRequest(Guid SessionId, Guid? RunId, string? Prompt);

public delegate IAsyncEnumerable<AgentEvent> RunMiddleware(HarnessRunRequest request,
    Func<CancellationToken, IAsyncEnumerable<AgentEvent>> next, CancellationToken ct);
public delegate Task<AgentMessage> ModelMiddleware(ModelRequest request,
    Func<ModelRequest, CancellationToken, Task<AgentMessage>> next, CancellationToken ct);
public delegate ValueTask<string> ToolMiddleware(AgentToolDefinition tool, JsonElement arguments,
    Func<JsonElement, CancellationToken, ValueTask<string>> next, CancellationToken ct);

public sealed class HarnessBuilder
{
    private readonly List<ModelProviderRegistration> providers = [];
    private readonly List<AgentModel> models = [];
    private readonly List<AgentTool> tools = [];
    private readonly List<Func<IReadOnlyList<AgentTool>>> generalToolSources = [];
    private readonly List<HarnessDefinition> presets = [];
    private readonly List<Func<ToolCall, bool>> approval = [];
    private readonly List<RunMiddleware> runs = [];
    private readonly List<ModelMiddleware> modelCalls = [];
    private readonly List<ToolMiddleware> toolCalls = [];

    public HarnessBuilder AddModule(IHarnessModule module) { module.Configure(this); return this; }

    public HarnessBuilder AddModels(IEnumerable<ModelProviderRegistration> registrations, IEnumerable<AgentModel> entries)
    {
        providers.AddRange(registrations);
        models.AddRange(entries);
        return this;
    }

    public HarnessBuilder AddTools(IEnumerable<AgentTool> entries) { tools.AddRange(entries); return this; }
    public HarnessBuilder AddGeneralTools(Func<IReadOnlyList<AgentTool>> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        generalToolSources.Add(source);
        return this;
    }

    public HarnessBuilder AddPreset(HarnessDefinition definition) { presets.Add(HarnessPlan.Compile(definition)); return this; }
    public HarnessBuilder RequireApproval(Func<ToolCall, bool> policy) { approval.Add(policy); return this; }
    public HarnessBuilder UseRun(RunMiddleware middleware) { runs.Add(middleware); return this; }
    public HarnessBuilder UseModel(ModelMiddleware middleware) { modelCalls.Add(middleware); return this; }
    public HarnessBuilder UseTool(ToolMiddleware middleware) { toolCalls.Add(middleware); return this; }

    public AgentRuntime Build(ISessionStore store, TurnAdmission? admission = null,
        Func<Guid, IReadOnlyList<AgentTool>>? workspaceTools = null, Func<ModelCall, ModelCost?>? price = null,
        Func<Guid, ProjectRules?>? workspaceRules = null, Func<IReadOnlyList<AgentTool>>? generalTools = null)
    {
        var policies = approval.ToArray();
        var sources = generalTools is null ? generalToolSources.ToArray() : [.. generalToolSources, generalTools];
        return new AgentRuntime(store, providers, models, admission, tools, presets, workspaceTools,
            price, call => policies.Any(policy => policy(call)), workspaceRules,
            sources.Length == 0 ? null : () => sources.SelectMany(source => source()).ToArray())
        {
            Pipeline = new(runs.ToArray(), modelCalls.ToArray(), toolCalls.ToArray())
        };
    }
}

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

    private sealed class ModelPipeline(IModelProvider provider, ModelMiddleware[] middleware) : IModelProvider
    {
        public ModelContextLimits? ContextLimits => provider.ContextLimits;

        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta, CancellationToken ct)
        {
            Func<ModelRequest, CancellationToken, Task<AgentMessage>> execute =
                (input, token) => provider.CompleteAsync(input, onDelta, token);
            foreach (var layer in middleware.Reverse())
            {
                var next = execute;
                execute = (input, token) => layer(input, next, token);
            }
            return execute(request, ct);
        }
    }
}

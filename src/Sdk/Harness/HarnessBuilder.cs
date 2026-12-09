using System.Text.Json;
using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

public interface IHarnessModule
{
    void Configure(HarnessBuilder builder);
}

public sealed record HarnessRunRequest(Guid SessionId, Guid? RunId, string? Prompt)
{
    public IReadOnlyList<AgentAttachment> Attachments { get; init; } = [];
    public string? TaskId { get; init; }
    public ApprovalDecision? Decision { get; init; }
    public int? Revision { get; init; }
    public Guid? InvocationId { get; init; }
}

public delegate IAsyncEnumerable<AgentEvent> RunMiddleware(HarnessRunRequest request,
    Func<CancellationToken, IAsyncEnumerable<AgentEvent>> next, CancellationToken ct);
public delegate Task<AgentMessage> ModelNext(ModelRequest request, Func<string, ValueTask>? onDelta, CancellationToken ct);
public delegate Task<AgentMessage> ModelMiddleware(ModelRequest request, Func<string, ValueTask>? onDelta,
    ModelNext next, CancellationToken ct);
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

    public AgentRuntime Build(ISessionStore store, HarnessOptions? options = null)
    {
        options ??= new();
        var policies = approval.ToArray();
        var hostPolicy = options.RequiresApproval;
        var sources = options.GeneralTools is null ? generalToolSources.ToArray() : [.. generalToolSources, options.GeneralTools];
        return new AgentRuntime(store, providers, models, tools, presets, options with
        {
            RequiresApproval = call => hostPolicy?.Invoke(call) == true || policies.Any(policy => policy(call)),
            GeneralTools = sources.Length == 0 ? null : () => sources.SelectMany(source => source()).ToArray()
        })
        {
            Pipeline = new(runs.ToArray(), modelCalls.ToArray(), toolCalls.ToArray())
        };
    }
}

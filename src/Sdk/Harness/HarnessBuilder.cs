using System.Text.Json;
using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

public interface IHarnessModule
{
    void Configure(HarnessBuilder builder);
}

public sealed record HarnessRunRequest(Guid SessionId, Guid? RunId, string? Prompt)
{
    public SkillSelection? Skill { get; init; }
    internal Guid? TurnExecutionId { get; init; }
    public IReadOnlyList<AgentAttachment> Attachments { get; init; } = [];
    public string? TaskId { get; init; }
    public ApprovalDecision? Decision { get; init; }
    public int? Revision { get; init; }
    public Guid? InvocationId { get; init; }
    public long? ExpectedSessionRevision { get; init; }
}

public delegate IAsyncEnumerable<AgentEvent> RunMiddleware(HarnessRunRequest request,
    Func<CancellationToken, IAsyncEnumerable<AgentEvent>> next, CancellationToken ct);
public delegate Task<AgentMessage> ModelNext(ModelRequest request, Func<string, ValueTask>? onDelta, CancellationToken ct);
public delegate Task<AgentMessage> ModelMiddleware(ModelRequest request, Func<string, ValueTask>? onDelta,
    ModelNext next, CancellationToken ct);
public delegate ValueTask<string> ToolMiddleware(AgentToolDefinition tool, JsonElement arguments,
    Func<JsonElement, CancellationToken, ValueTask<string>> next, CancellationToken ct);

public sealed partial class HarnessBuilder
{
    private readonly List<ModelProviderRegistration> providers = [];
    private readonly List<AgentModel> models = [];
    private readonly List<AgentTool> tools = [];
    private readonly List<Func<IReadOnlyList<AgentTool>>> generalToolSources = [];
    private readonly List<HarnessDefinition> presets = [];
    private readonly List<Func<ToolCall, bool>> approval = [];
    private readonly List<MiddlewareRegistration<RunMiddleware>> runs = [];
    private readonly List<MiddlewareRegistration<ModelMiddleware>> modelCalls = [];
    private readonly List<MiddlewareRegistration<ToolMiddleware>> toolCalls = [];
    private readonly Dictionary<string, HarnessComponent> components = new(StringComparer.Ordinal);
    private readonly List<string> compatibility = [];
    private readonly List<IToolAuthorizer> authorizers = [];
    private readonly List<IToolResultProjector> projectors = [];
    private readonly List<ITextFilter> filters = [];
    private readonly List<IHarnessObserver> observers = [];
    private readonly List<string> authorizerIds = [];
    private readonly List<string> projectorIds = [];
    private readonly List<string> filterIds = [];
    private readonly List<string> observerIds = [];

    public HarnessBuilder AddAuthorizer(HarnessComponent component, IToolAuthorizer authorizer)
    { ArgumentNullException.ThrowIfNull(authorizer); authorizerIds.Add(Register(component, ordered: false).Id); authorizers.Add(authorizer); return this; }
    public HarnessBuilder AddToolResultProjector(HarnessComponent component, IToolResultProjector projector)
    { ArgumentNullException.ThrowIfNull(projector); projectorIds.Add(Register(component, ordered: false).Id); projectors.Add(projector); return this; }
    public HarnessBuilder AddTextFilter(HarnessComponent component, ITextFilter filter)
    { ArgumentNullException.ThrowIfNull(filter); filterIds.Add(Register(component, ordered: false).Id); filters.Add(filter); return this; }
    public HarnessBuilder AddObserver(HarnessComponent component, IHarnessObserver observer)
    { ArgumentNullException.ThrowIfNull(observer); observerIds.Add(Register(component, ordered: false).Id); observers.Add(observer); return this; }

    public HarnessBuilder AddModule(IHarnessModule module) =>
        AddModule(new("module:" + module.GetType().FullName), module);
    public HarnessBuilder AddModule(HarnessComponent component, IHarnessModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        Register(component, ordered: false);
        module.Configure(this);
        return this;
    }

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
        compatibility.Add(HarnessComposition.Describe(source));
        return this;
    }

    public HarnessBuilder AddPreset(HarnessDefinition definition) { presets.Add(HarnessPlan.Compile(definition)); return this; }
    public HarnessBuilder RequireApproval(Func<ToolCall, bool> policy)
    { ArgumentNullException.ThrowIfNull(policy); approval.Add(policy); compatibility.Add(HarnessComposition.Describe(policy)); return this; }
    public HarnessBuilder UseRun(RunMiddleware middleware) => UseRun(Legacy("run", runs.Count, middleware), middleware);
    public HarnessBuilder UseModel(ModelMiddleware middleware) => UseModel(Legacy("model", modelCalls.Count, middleware), middleware);
    public HarnessBuilder UseTool(ToolMiddleware middleware) => UseTool(Legacy("tool", toolCalls.Count, middleware), middleware);
    public HarnessBuilder UseRun(HarnessComponent component, RunMiddleware middleware) => UseRunFactory(component, () => new(middleware));
    public HarnessBuilder UseModel(HarnessComponent component, ModelMiddleware middleware) => UseModelFactory(component, () => new(middleware));
    public HarnessBuilder UseTool(HarnessComponent component, ToolMiddleware middleware) => UseToolFactory(component, () => new(middleware));
    public HarnessBuilder UseRunFactory(HarnessComponent component, Func<HarnessMiddlewareInstance<RunMiddleware>> factory)
    { ArgumentNullException.ThrowIfNull(factory); runs.Add(new(Register(component), factory)); return this; }
    public HarnessBuilder UseModelFactory(HarnessComponent component, Func<HarnessMiddlewareInstance<ModelMiddleware>> factory)
    { ArgumentNullException.ThrowIfNull(factory); modelCalls.Add(new(Register(component), factory)); return this; }
    public HarnessBuilder UseToolFactory(HarnessComponent component, Func<HarnessMiddlewareInstance<ToolMiddleware>> factory)
    { ArgumentNullException.ThrowIfNull(factory); toolCalls.Add(new(Register(component), factory)); return this; }

    private static HarnessComponent Legacy(string stage, int index, Delegate middleware) =>
        new($"legacy:{stage}:{index}", HarnessComposition.Hash(HarnessComposition.Describe(middleware)));

    private HarnessComponent Register(HarnessComponent component, bool ordered = true)
    {
        var frozen = HarnessComposition.Freeze(component);
        if (!ordered && (frozen.Before!.Count > 0 || frozen.After!.Count > 0))
            throw new ArgumentException("Only middleware registrations can declare middleware ordering.");
        if (!components.TryAdd(frozen.Id, frozen)) throw new ArgumentException($"Duplicate component '{frozen.Id}'.");
        return frozen;
    }

    public AgentRuntime Build(ISessionStore store, HarnessOptions? options = null)
    {
        options ??= new();
        options = options with { CallbackIdentityAliases = HarnessCallbackIdentity.Freeze(options.CallbackIdentityAliases) };
        var orderedRuns = HarnessComposition.Order(runs);
        var orderedModels = HarnessComposition.Order(modelCalls);
        var orderedTools = HarnessComposition.Order(toolCalls);
        var composition = new HarnessComposition(orderedRuns, orderedModels, orderedTools, HarnessComposition.Hash(new
        {
            Components = components.Values.ToArray(),
            Runs = orderedRuns.Select(entry => entry.Component.Id).ToArray(),
            Models = orderedModels.Select(entry => entry.Component.Id).ToArray(),
            Tools = orderedTools.Select(entry => entry.Component.Id).ToArray(),
            Authorizers = authorizerIds.ToArray(), Projectors = projectorIds.ToArray(),
            Filters = filterIds.ToArray(), Observers = observerIds.ToArray(),
            Compatibility = HarnessCallbackIdentity.Apply(compatibility, options.CallbackIdentityAliases),
            HostApproval = HarnessCallbackIdentity.Apply(HarnessComposition.Describe(options.RequiresApproval), options.CallbackIdentityAliases),
            HostGeneralTools = HarnessCallbackIdentity.Apply(HarnessComposition.Describe(options.GeneralTools), options.CallbackIdentityAliases)
        }), authorizers.ToArray(), projectors.ToArray(), filters.ToArray(), observers.ToArray(), options.PolicyDiagnostic);
        var policies = approval.ToArray();
        var hostPolicy = options.RequiresApproval;
        var sources = options.GeneralTools is null ? generalToolSources.ToArray() : [.. generalToolSources, options.GeneralTools];
        var runtime = new AgentRuntime(store, providers, models, tools, presets, options with
        {
            BuilderApproval = true,
            RequiresApproval = call => hostPolicy?.Invoke(call) == true || policies.Any(policy => policy(call)),
            GeneralTools = sources.Length == 0 ? null : () => sources.SelectMany(source => source()).ToArray()
        })
        {
            Composition = composition
        };
        CompileProfiles(runtime, store, options);
        return runtime;
    }
}

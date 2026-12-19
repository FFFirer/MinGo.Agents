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
    public Guid? TurnExecutionId { get; init; }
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
    private readonly List<HarnessComponent> generalToolComponents = [];
    private readonly List<HarnessDefinition> presets = [];
    private readonly List<Func<ToolCall, bool>> approval = [];
    private readonly List<Func<ToolCall, bool>> implicitApprovalPolicies = [];
    private readonly List<HarnessComponent> approvalComponents = [];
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
    public HarnessBuilder AddGeneralTools(Func<IReadOnlyList<AgentTool>> source) =>
        AddGeneralTools(new HarnessComponent($"general-tools:{generalToolSources.Count}", "1"), source);
    public HarnessBuilder AddGeneralTools(HarnessComponent component, Func<IReadOnlyList<AgentTool>> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var frozen = Register(component, ordered: false);
        generalToolSources.Add(source);
        generalToolComponents.Add(frozen);
        compatibility.Add(HarnessCallbackIdentity.Describe(frozen));
        return this;
    }

    public HarnessBuilder AddPreset(HarnessDefinition definition) { presets.Add(HarnessPlan.Compile(definition)); return this; }
    public HarnessBuilder RequireApproval(Func<ToolCall, bool> policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        RequireApproval(new HarnessComponent($"approval:{approval.Count}", HarnessCallbackIdentity.DescribeMethod(policy)), policy);
        implicitApprovalPolicies.Add(policy);
        return this;
    }
    public HarnessBuilder RequireApproval(HarnessComponent component, Func<ToolCall, bool> policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var frozen = Register(component, ordered: false);
        approval.Add(policy);
        approvalComponents.Add(frozen);
        compatibility.Add(HarnessCallbackIdentity.Describe(frozen));
        return this;
    }
    public HarnessBuilder UseRun(RunMiddleware middleware) => UseRun(Legacy("run", runs.Count), middleware);
    public HarnessBuilder UseModel(ModelMiddleware middleware) => UseModel(Legacy("model", modelCalls.Count), middleware);
    public HarnessBuilder UseTool(ToolMiddleware middleware) => UseTool(Legacy("tool", toolCalls.Count), middleware);
    public HarnessBuilder UseRun(HarnessComponent component, RunMiddleware middleware) => UseRunFactory(component, () => new(middleware));
    public HarnessBuilder UseModel(HarnessComponent component, ModelMiddleware middleware) => UseModelFactory(component, () => new(middleware));
    public HarnessBuilder UseTool(HarnessComponent component, ToolMiddleware middleware) => UseToolFactory(component, () => new(middleware));
    public HarnessBuilder UseRunFactory(HarnessComponent component, Func<HarnessMiddlewareInstance<RunMiddleware>> factory)
    { ArgumentNullException.ThrowIfNull(factory); runs.Add(new(Register(component), factory)); return this; }
    public HarnessBuilder UseModelFactory(HarnessComponent component, Func<HarnessMiddlewareInstance<ModelMiddleware>> factory)
    { ArgumentNullException.ThrowIfNull(factory); modelCalls.Add(new(Register(component), factory)); return this; }
    public HarnessBuilder UseToolFactory(HarnessComponent component, Func<HarnessMiddlewareInstance<ToolMiddleware>> factory)
    { ArgumentNullException.ThrowIfNull(factory); toolCalls.Add(new(Register(component), factory)); return this; }

    private static HarnessComponent Legacy(string stage, int index) => new($"legacy:{stage}:{index}", "1");

    private HarnessComponent Register(HarnessComponent component, bool ordered = true)
    {
        var frozen = HarnessComposition.Freeze(component);
        if (!ordered && (frozen.Before!.Count > 0 || frozen.After!.Count > 0))
            throw new ArgumentException("Only middleware registrations can declare middleware ordering.");
        if (!components.TryAdd(frozen.Id, frozen)) throw new ArgumentException($"Duplicate component '{frozen.Id}'.");
        return frozen;
    }

    public AgentRuntime Build(ISessionStore store, HarnessOptions? options = null) => BuildCore(store, options, null);

    private AgentRuntime BuildCore(ISessionStore store, HarnessOptions? options, object? registrationGate)
    {
        options ??= new();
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
            Compatibility = compatibility,
            HostApproval = HarnessCallbackIdentity.Describe(options.RequiresApproval, options.RequiresApprovalComponent),
            HostGeneralTools = HarnessCallbackIdentity.Describe(options.GeneralTools, options.GeneralToolsComponent)
        }), authorizers.ToArray(), projectors.ToArray(), filters.ToArray(), observers.ToArray(), options.PolicyDiagnostic);
        var policies = approval.ToArray();
        var hostPolicy = options.RequiresApproval;
        var sources = options.GeneralTools is null ? generalToolSources.ToArray() : [.. generalToolSources, options.GeneralTools];
        var generalComponents = options.GeneralTools is null ? generalToolComponents.ToArray() :
            [.. generalToolComponents, options.GeneralToolsComponent ?? new HarnessComponent("host:general-tools", "1")];
        var generalComponent = sources.Length == 0 ? null : Combine("builder:general-tools", generalComponents);
        var approvals = hostPolicy is null ? approvalComponents.ToArray() :
            [.. approvalComponents, options.RequiresApprovalComponent ?? new HarnessComponent("host:requires-approval", "1")];
        var approvalComponent = approvals.Length == 0 ? null : Combine("builder:requires-approval", approvals);
        var legacySimple = profileDocument is null &&
            options.RequiresApproval is null && options.GeneralTools is null &&
            options.WorkspaceTools is null && options.WorkspaceRules is null &&
            options.WorkspaceAvailable is null && options.WorkspaceIdentity is null &&
            options.AllowSkill is null && options.Skills is null &&
            options.Price is null && options.Admission is null &&
            runs.Count == 0 && modelCalls.Count == 0 && toolCalls.Count == 0 &&
            implicitApprovalPolicies.Count == approval.Count &&
            components.Count == implicitApprovalPolicies.Count &&
            compatibility.Count == implicitApprovalPolicies.Count &&
            authorizers.Count == 0 && projectors.Count == 0 && filters.Count == 0 && observers.Count == 0 &&
            generalToolSources.Count == 0;
        var legacyBuilder = new LegacyBuilderCompatibility(legacySimple, Array.AsReadOnly(implicitApprovalPolicies.ToArray()));
        var runtime = new AgentRuntime(store, providers, models, tools, presets, options with
        {
            BuilderApproval = true,
            LegacyBuilder = legacyBuilder,
            RequiresApproval = call => hostPolicy?.Invoke(call) == true || policies.Any(policy => policy(call)),
            RequiresApprovalComponent = approvalComponent,
            GeneralTools = sources.Length == 0 ? null : () => sources.SelectMany(source => source()).ToArray(),
            GeneralToolsComponent = generalComponent
        }, composition, registrationGate);
        CompileProfiles(runtime, store, options);
        return runtime;
    }

    private static HarnessComponent Combine(string id, IReadOnlyList<HarnessComponent> parts) =>
        parts.Count == 1 ? parts[0] : new HarnessComponent(id,
            HarnessComposition.Hash(parts.Select(part => new { part.Id, part.Version }).ToArray()));
}

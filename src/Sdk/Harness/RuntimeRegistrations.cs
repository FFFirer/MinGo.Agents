using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

internal sealed class RuntimeRegistrations(IEnumerable<ModelProviderRegistration> providers,
    IEnumerable<AgentModel> models, IEnumerable<AgentTool> tools, IEnumerable<HarnessDefinition> plans)
{
    internal volatile AgentModelCatalog Catalog = new(providers, models);
    internal volatile IReadOnlyDictionary<string, AgentTool> Tools = FreezeTools(tools);
    internal IReadOnlyDictionary<string, HarnessDefinition> Plans { get; private set; } = plans.Select(HarnessPlan.Compile)
        .ToDictionary(plan => plan.Id, StringComparer.Ordinal);
    internal void AddPlan(HarnessDefinition plan) => Plans = Plans.Values.Append(plan).ToDictionary(item => item.Id, StringComparer.Ordinal);

    internal static IReadOnlyDictionary<string, AgentTool> FreezeTools(IEnumerable<AgentTool> tools) => tools.Select(tool =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tool.Definition.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(tool.Revision);
        return tool with { Definition = tool.Definition with { Parameters = tool.Definition.Parameters.Clone() } };
    }).ToDictionary(tool => tool.Definition.Name, StringComparer.Ordinal);

    internal IReadOnlyDictionary<string, AgentTool> ResolveTools(AgentSession session, HarnessDefinition plan, HarnessOptions options)
    {
        var registered = Tools.Values;
        if (session.WorkspaceId is { } workspace && options.WorkspaceTools is not null)
            registered = registered.Concat(options.WorkspaceTools(workspace));
        // Reject duplicate names before filtering, including collisions across tool sources.
        var available = FreezeTools(registered);
        var selected = available.Where(entry => plan.ToolNames.Contains(entry.Key, StringComparer.Ordinal)).Select(entry => entry.Value);
        if (plan.IncludeGeneralTools && options.GeneralTools is not null)
            selected = selected.Concat(options.GeneralTools());
        var allowed = FreezeTools(selected);
        if (plan.RequiredTools.Any(name => !allowed.ContainsKey(name)))
            throw new InvalidOperationException("A required harness tool is unavailable.");
        return allowed;
    }
}

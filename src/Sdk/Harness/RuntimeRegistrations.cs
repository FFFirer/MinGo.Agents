using System.Collections.ObjectModel;
using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

internal sealed record RuntimeRegistrationSnapshot(
    AgentModelCatalog Catalog,
    IReadOnlyDictionary<string, AgentTool> Tools,
    IReadOnlyDictionary<string, HarnessDefinition> Plans);

internal sealed class RuntimeRegistrations
{
    private readonly object gate;
    private RuntimeRegistrationSnapshot snapshot;

    internal RuntimeRegistrations(IEnumerable<ModelProviderRegistration> providers,
        IEnumerable<AgentModel> models, IEnumerable<AgentTool> tools, IEnumerable<HarnessDefinition> plans,
        object? gate = null)
    {
        this.gate = gate ?? new object();
        snapshot = new(new AgentModelCatalog(providers, models), FreezeTools(tools),
            FreezePlans(plans.Select(HarnessPlan.Compile)));
    }

    internal object Gate => gate;
    internal RuntimeRegistrationSnapshot State => Volatile.Read(ref snapshot);
    internal AgentModelCatalog Catalog => State.Catalog;
    internal IReadOnlyDictionary<string, AgentTool> Tools => State.Tools;
    internal IReadOnlyDictionary<string, HarnessDefinition> Plans => State.Plans;

    /// <summary>Single atomic replacement path for every registration write; callers hold <see cref="Gate"/>.</summary>
    internal void Replace(RuntimeRegistrationSnapshot next) => Volatile.Write(ref snapshot, next);

    internal void AddPlan(HarnessDefinition plan) => AddPlans([plan]);

    internal void AddPlans(IEnumerable<HarnessDefinition> plans)
    {
        lock (gate)
        {
            var current = snapshot;
            Replace(current with { Plans = FreezePlans(current.Plans.Values.Concat(plans)) });
        }
    }

    private static IReadOnlyDictionary<string, HarnessDefinition> FreezePlans(IEnumerable<HarnessDefinition> plans) =>
        new ReadOnlyDictionary<string, HarnessDefinition>(plans.ToDictionary(item => item.Id, StringComparer.Ordinal));

    internal static IReadOnlyDictionary<string, AgentTool> FreezeTools(IEnumerable<AgentTool> tools) =>
        new ReadOnlyDictionary<string, AgentTool>(tools.Select(tool =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(tool.Definition.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(tool.Revision);
            return tool with { Definition = tool.Definition with { Parameters = tool.Definition.Parameters.Clone() } };
        }).ToDictionary(tool => tool.Definition.Name, StringComparer.Ordinal));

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

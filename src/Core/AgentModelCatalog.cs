namespace MinGo.Agents.Core;

public sealed class AgentModelCatalog(IEnumerable<IModelProvider> providers, IEnumerable<AgentModel> models)
{
    internal IReadOnlyDictionary<string, IModelProvider> Providers { get; } = providers.ToDictionary(p => p.Id);
    internal IReadOnlyDictionary<string, AgentModel> Models { get; } = models.ToDictionary(m => m.Id);
}

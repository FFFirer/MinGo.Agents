using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

public sealed class ModelProviderRegistration
{
    public ModelProviderRegistration(string id, IModelProvider provider) { Id = id; Provider = provider; }
    public ModelProviderRegistration(string id, IModelRouteResolver resolver) { Id = id; Resolver = resolver; }

    public string Id { get; }
    internal IModelProvider? Provider { get; }
    internal IModelRouteResolver? Resolver { get; }
}

public sealed class AgentModelCatalog(IEnumerable<ModelProviderRegistration> providers, IEnumerable<AgentModel> models)
{
    internal IReadOnlyDictionary<string, ModelProviderRegistration> Providers { get; } = providers.ToDictionary(p => p.Id);
    internal IReadOnlyDictionary<string, AgentModel> Models { get; } = models.ToDictionary(m => m.Id);
}

using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

public sealed class ModelProviderRegistration
{
    public ModelProviderRegistration(string id, IModelProvider provider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(provider);
        Id = id; Provider = provider;
    }
    public ModelProviderRegistration(string id, IModelRouteResolver resolver)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(resolver);
        Id = id; Resolver = resolver;
    }
    public string Id { get; }
    public string Revision { get; init; } = "1";
    internal IModelProvider? Provider { get; }
    internal IModelRouteResolver? Resolver { get; }
}

public sealed class AgentModelCatalog
{
    internal IReadOnlyDictionary<string, ModelProviderRegistration> Providers { get; }
    internal IReadOnlyDictionary<string, AgentModel> Models { get; }

    public AgentModelCatalog(IEnumerable<ModelProviderRegistration> providers, IEnumerable<AgentModel> models)
    {
        Providers = providers.Select(provider =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(provider.Revision);
            return provider;
        }).ToDictionary(provider => provider.Id, StringComparer.Ordinal);
        Models = models.Select(model =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(model.Id);
            ArgumentException.ThrowIfNullOrWhiteSpace(model.Name);
            if (!Providers.ContainsKey(model.Provider))
                throw new ArgumentException($"Model '{model.Id}' refers to unregistered provider '{model.Provider}'.", nameof(models));
            if (model.DefaultReasoningEffort is { } effort && !model.ReasoningEfforts.Contains(effort))
                throw new ArgumentException($"Model '{model.Id}' has an unsupported default reasoning effort.", nameof(models));
            return model with { ReasoningEfforts = Array.AsReadOnly(model.ReasoningEfforts.ToArray()),
                Protocols = Array.AsReadOnly(model.Protocols.Select(p => p with {
                    InputModalities = Array.AsReadOnly(p.InputModalities.ToArray()),
                    ReasoningEfforts = Array.AsReadOnly(p.ReasoningEfforts.ToArray()) }).ToArray()) };
        }).ToDictionary(model => model.Id, StringComparer.Ordinal);
    }
}

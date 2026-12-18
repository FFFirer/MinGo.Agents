namespace MinGo.Agents.Core;

public sealed record ModelRouteBinding(string ProviderId, string Model, string Protocol, string Revision);

public interface IModelRouteResolver
{
    /// <summary>Selects a route for the requested protocol. Returns null when explicit protocol selection is unsupported by this resolver.</summary>
    (ModelRouteBinding Binding, IModelProvider Provider)? SelectRoute(string model, string? protocol, bool preferTools) =>
        protocol is null ? BindRoute(model, null, preferTools) : null;
    (ModelRouteBinding Binding, IModelProvider Provider) BindRoute(string model, ModelRouteBinding? binding,
        bool preferTools, bool requireUnambiguous = false);
}

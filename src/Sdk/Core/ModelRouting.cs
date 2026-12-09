namespace MinGo.Agents.Core;

public sealed record ModelRouteBinding(string ProviderId, string Model, string Protocol, string Revision);

public interface IModelRouteResolver
{
    (ModelRouteBinding Binding, IModelProvider Provider) SelectRoute(string model, string? protocol, bool preferTools) =>
        protocol is null ? BindRoute(model, null, preferTools) : throw new ArgumentException("Explicit protocol selection is unsupported.");
    (ModelRouteBinding Binding, IModelProvider Provider) BindRoute(string model, ModelRouteBinding? binding,
        bool preferTools, bool requireUnambiguous = false);
}

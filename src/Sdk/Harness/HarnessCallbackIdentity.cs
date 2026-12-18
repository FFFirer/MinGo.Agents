namespace MinGo.Agents.Harness;

/// <summary>Declarative callback identity: component ID, version and a semantic hash of the declared parts.
/// Hosts bump the version when captured callback behavior changes; build output, method renames and registration order do not affect identity.</summary>
public static class HarnessCallbackIdentity
{
    public static string Describe(HarnessComponent? component) => component is null
        ? "" : $"{component.Id}@{component.Version}:{SemanticHash(component)}";

    internal static string Describe(Delegate? callback, HarnessComponent? component) =>
        callback is null ? "" : component is null ? "undeclared:" + callback.GetType().FullName : Describe(component);

    internal static string SemanticHash(HarnessComponent component) =>
        HarnessComposition.Hash(new { component.Id, component.Version, component.Before, component.After });
}

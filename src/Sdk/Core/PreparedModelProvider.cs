namespace MinGo.Agents.Core;

/// <summary>A model pipeline calls prepare after middleware, immediately before dispatching to its provider.</summary>
public interface IPreparedModelProvider : IModelProvider
{
    Task<AgentMessage> CompletePreparedAsync(ModelRequest request, Func<string, ValueTask>? onDelta,
        Func<ModelRequest, ModelRequest> prepare, CancellationToken ct);
}

public sealed class PreparedModelProvider(IModelProvider provider, Func<ModelRequest, ModelRequest> prepare) : IModelProvider
{
    public ModelContextLimits? ContextLimits => provider.ContextLimits;
    public IReadOnlyList<string> InputModalities => provider.InputModalities;
    public ModelProviderCapabilities Capabilities => provider.Capabilities;
    public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta, CancellationToken ct) =>
        provider is IPreparedModelProvider pipeline
            ? pipeline.CompletePreparedAsync(request, onDelta, prepare, ct)
            : provider.CompleteAsync(prepare(request), onDelta, ct);
}

internal sealed class ContextLimitException : Exception;

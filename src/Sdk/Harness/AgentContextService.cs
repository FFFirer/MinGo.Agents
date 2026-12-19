using MinGo.Agents.Core;
using static MinGo.Agents.Harness.RunRecovery;

namespace MinGo.Agents.Harness;

/// <summary>Context diagnostics and manual compression.</summary>
internal sealed class AgentContextService(AgentRuntime runtime)
{
    private SessionContextManager ContextManager(AgentSession session)
    {
        AgentRuntime.RequireLocal(session);
        var effective = runtime.ForPlan(session.Plan);
        return new(runtime.Store, effective.Registrations, effective.Options, new([], [], []));
    }

    public async Task<SessionContextSnapshot?> GetContextAsync(Guid id, CancellationToken ct = default)
    {
        var session = await runtime.Store.GetAsync(id, ct);
        if (session is null) return null;
        var (_, limits, request) = ContextManager(session).ContextRequest(session);
        var projection = ContextProjector.Project(request, limits, 0).Diagnostics;
        projection = projection with { MessageTokens = projection.Before.EstimatedInputTokens - projection.SystemTokens - projection.ToolDefinitionTokens };
        return new(DateTimeOffset.UtcNow, session.Revision, projection, session.ContextSummary,
            !runtime.IsRunning(id) && !session.Runs.Any(IsBlocking)
            && SessionContextManager.CompressionBoundary(session) > (session.ContextSummary?.MessageCount ?? 0))
            { AutoCompress = session.AutoCompressContext, Operations = session.ContextOperations, LastOperation = session.ContextOperations.LastOrDefault(),
                CanConfigure = !runtime.IsRunning(id) && !session.Runs.Any(IsBlocking) };
    }

    public async Task<AgentSession?> CompressContextAsync(Guid id, CancellationToken ct = default)
    {
        await runtime.InitializeModelCallsAsync(ct);
        using var operation = runtime.Operations.Enter(id, running: true);
        var session = await runtime.Store.GetAsync(id, ct);
        if (session is null) return null;
        AgentRuntime.RequireLocal(session);
        if (session.Runs.Any(IsBlocking)) throw new SessionBusyException();
        var effective = runtime.ForPlan(session.Plan);
        var catalog = effective.Registrations.Catalog;
        var model = catalog.Models.GetValueOrDefault(session.ModelId)
            ?? throw new InvalidOperationException("The session model is unavailable.");
        runtime.Options.Admission?.Enter(model.Provider);
        try
        {
            await using var scope = await effective.Composition.OpenAsync();
            var result = await new SessionContextManager(runtime.Store, effective.Registrations, effective.Options, scope.Pipeline).CompressAsync(session, "manual", ct, catalogSnapshot: catalog);
            if (result.Error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(result.Error).Throw();
            return result.Session;
        }
        finally { runtime.Options.Admission?.Exit(model.Provider); }
    }
}

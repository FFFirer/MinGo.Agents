using MinGo.Agents.Core;
using static MinGo.Agents.Harness.RunRecovery;
namespace MinGo.Agents.Harness;
public sealed partial class AgentRuntime
{
    private SessionContextManager ContextManager(AgentSession session)
    {
        RequireLocal(session);
        var effective = ForPlan(session.Plan);
        return new(store, effective.registrations, effective.options, new([], [], []));
    }
    public async Task<SessionContextSnapshot?> GetContextAsync(Guid id, CancellationToken ct = default)
    {
        var session = await store.GetAsync(id, ct);
        if (session is null) return null;
        var (_, limits, request) = ContextManager(session).ContextRequest(session);
        var projection = ContextProjector.Project(request, limits, 0).Diagnostics;
        projection = projection with { MessageTokens = projection.Before.EstimatedInputTokens - projection.SystemTokens - projection.ToolDefinitionTokens };
        return new(DateTimeOffset.UtcNow, session.Revision, projection, session.ContextSummary,
            !IsRunning(id) && !session.Runs.Any(IsBlocking)
            && SessionContextManager.CompressionBoundary(session) > (session.ContextSummary?.MessageCount ?? 0))
            { AutoCompress = session.AutoCompressContext, Operations = session.ContextOperations, LastOperation = session.ContextOperations.LastOrDefault(),
                CanConfigure = !IsRunning(id) && !session.Runs.Any(IsBlocking) };
    }
    public async Task<AgentSession?> ConfigureAutoContextAsync(Guid id, bool enabled, CancellationToken ct = default)
    {
        using var operation = operations.Enter(id);
        var session = await store.GetAsync(id, ct);
        if (session is null) return null;
        RequireLocal(session);
        if (session.Runs.Any(IsBlocking)) throw new SessionBusyException();
        if (session.AutoCompressContext == enabled) return session;
        return await store.CommitAsync(session with { AutoCompressContext = enabled, UpdatedAt = DateTimeOffset.UtcNow }, session.Revision, ct);
    }
    public async Task<AgentSession?> CompressContextAsync(Guid id, CancellationToken ct = default)
    {
        await InitializeModelCallsAsync(ct);
        using var operation = operations.Enter(id, running: true);
        var session = await store.GetAsync(id, ct);
        if (session is null) return null;
        RequireLocal(session);
        if (session.Runs.Any(IsBlocking)) throw new SessionBusyException();
        var model = registrations.Catalog.Models.GetValueOrDefault(session.ModelId)
            ?? throw new InvalidOperationException("The session model is unavailable.");
        options.Admission?.Enter(model.Provider);
        try
        {
            var effective = ForPlan(session.Plan);
            await using var scope = await effective.Composition.OpenAsync();
            var result = await new SessionContextManager(store, effective.registrations, effective.options, scope.Pipeline).CompressAsync(session, "manual", ct);
            if (result.Error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(result.Error).Throw();
            return result.Session;
        }
        finally { options.Admission?.Exit(model.Provider); }
    }
}

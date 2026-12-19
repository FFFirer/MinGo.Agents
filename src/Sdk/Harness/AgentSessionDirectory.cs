using MinGo.Agents.Core;
using static MinGo.Agents.Harness.RunRecovery;

namespace MinGo.Agents.Harness;

/// <summary>Session listing, lookup, creation, deletion and renaming.
/// List/get apply <see cref="RunRecovery.RecoverInterrupted"/> as a non-persisted read-time projection to idle local
/// sessions; see <see cref="RunRecovery"/> for the derived-state contract.</summary>
internal sealed class AgentSessionDirectory(AgentRuntime runtime)
{
    public async Task<AgentSession[]> ListAsync(CancellationToken ct = default) =>
        (await runtime.Store.ListAsync(ct)).Select(session => runtime.IsRunning(session.Id) ? session : session with
            { Runs = session.Runs.Select(RecoverInterrupted).ToArray() }).ToArray();

    public async Task<AgentSession?> GetAsync(Guid id, CancellationToken ct = default)
    {
        var session = await runtime.Store.GetAsync(id, ct);
        return session is not null && !runtime.IsRunning(id)
            ? session with { Runs = session.Runs.Select(RecoverInterrupted).ToArray() } : session;
    }

    public async Task<AgentSession> CreateAsync(string modelId, string? title, string harnessId, Guid? workspaceId = null,
        string? reasoningEffort = null, CancellationToken ct = default)
    {
        var registrations = runtime.Registrations;
        if (string.IsNullOrWhiteSpace(harnessId) || !registrations.Plans.TryGetValue(harnessId, out var plan))
            throw new ArgumentException("Unknown harness.", nameof(harnessId));
        var effective = runtime.ForPlan(plan);
        if (string.IsNullOrWhiteSpace(modelId)) modelId = plan.Profile?.DefaultModel ?? modelId;
        AgentRuntime.CheckProfileModel(plan, modelId);
        var catalog = effective.Registrations.Catalog;
        if (!catalog.Models.TryGetValue(modelId, out var model))
            throw new ArgumentException("Unknown model.");
        if (reasoningEffort is not null && !model.ReasoningEfforts.Contains(reasoningEffort))
            throw new ArgumentException("Unsupported model reasoning effort.", nameof(reasoningEffort));
        var session = new AgentSession(Guid.NewGuid(), string.IsNullOrWhiteSpace(title) ? "新会话" : title.Trim(),
            modelId, DateTimeOffset.UtcNow, []) { HarnessId = harnessId, Plan = plan, WorkspaceId = workspaceId,
                ReasoningEffort = reasoningEffort ?? model.DefaultReasoningEffort };
        if (plan.Profile is { } binding)
        {
            var registration = catalog.Providers[model.Provider];
            var provider = registration.Resolver?.BindRoute(model.Name, null, plan.ToolNames.Count > 0).Provider ?? registration.Provider;
            var maximum = provider?.ContextLimits ?? ModelContextLimits.Default;
            if (binding.ContextTokens is { } context)
            {
                var output = binding.OutputTokens ?? Math.Min(maximum.ReservedOutputTokens, Math.Max(1, context / 4));
                if (context > maximum.WindowTokens || output > (maximum.MaxOutputTokens ?? maximum.ReservedOutputTokens))
                    throw new ArgumentException("Profile context budget exceeds model capability.");
                session = session with { ContextLimits = new(context, output) };
            }
            try { effective.Registrations.ResolveTools(session, plan, effective.Options); }
            catch (InvalidOperationException error) { throw new ArgumentException("A required profile tool is unavailable for this session.", error); }
        }
        return await runtime.Store.CommitAsync(session, null, ct);
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        using var operation = runtime.Operations.Enter(id);
        return await runtime.Store.DeleteAsync(id, ct);
    }

    public Task<AgentSession?> RenameAsync(Guid id, string title, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        return runtime.MutateSessionAsync(id, null,
            session => session with { Title = title.Trim(), UpdatedAt = DateTimeOffset.UtcNow }, ct);
    }
}

using System.Runtime.CompilerServices;

namespace MinGo.Agents.Core;

public sealed class AgentRuntime(ISessionStore store, IEnumerable<IModelProvider> providers,
    IEnumerable<AgentModel> models, TurnAdmission? admission = null)
{
    private volatile AgentModelCatalog catalog = new(providers, models);
    public void SetModelCatalog(AgentModelCatalog next) => catalog = next;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> active = new();

    public AgentModel[] Models => catalog.Models.Values.ToArray();

    public Task<AgentSession[]> ListAsync(CancellationToken ct = default) => store.ListAsync(ct);
    public Task<AgentSession?> GetAsync(Guid id, CancellationToken ct = default) => store.GetAsync(id, ct);

    public async Task<AgentSession> CreateAsync(string modelId, string? title = null, CancellationToken ct = default)
    {
        if (!catalog.Models.ContainsKey(modelId))
            throw new ArgumentException("Unknown model.");

        var session = new AgentSession(Guid.NewGuid(), string.IsNullOrWhiteSpace(title) ? "新会话" : title.Trim(),
            modelId, DateTimeOffset.UtcNow, []);
        await store.SaveAsync(session, ct);
        return session;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        Enter(id);
        try { return await store.DeleteAsync(id, ct); }
        finally { active.TryRemove(id, out _); }
    }

    public async Task<AgentSession?> RenameAsync(Guid id, string title, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        Enter(id);
        try
        {
            var session = await store.GetAsync(id, ct);
            if (session is null) return null;
            session = session with { Title = title.Trim(), UpdatedAt = DateTimeOffset.UtcNow };
            await store.SaveAsync(session, ct);
            return session;
        }
        finally { active.TryRemove(id, out _); }
    }

    public async IAsyncEnumerable<AgentEvent> RunAsync(Guid id, string prompt,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        Enter(id);
        string? admittedProvider = null;
        try
        {
            var session = await store.GetAsync(id, ct) ?? throw new KeyNotFoundException();
            var current = catalog;
            if (!current.Models.TryGetValue(session.ModelId, out var model))
                throw new InvalidOperationException("The session model is no longer configured.");
            var provider = current.Providers[model.Provider];
            ct.ThrowIfCancellationRequested();
            admission?.Enter(model.Provider);
            admittedProvider = model.Provider;
            var history = session.Messages.ToList();
            history.Add(new AgentMessage("user", prompt.Trim()));
            var response = new System.Text.StringBuilder();
            var context = history.ToList();
            for (var round = 0; ; round++)
            {
                if (round == 4)
                    throw new InvalidOperationException("Tool round limit reached.");

                ToolCall? call = null;
                var step = new System.Text.StringBuilder();
                await foreach (var update in provider.GenerateAsync(id, model.Name, context.ToArray(), ct).WithCancellation(ct))
                {
                    if (update.Text is { Length: > 0 } delta)
                    {
                        step.Append(delta);
                        response.Append(delta);
                        yield return new AgentEvent("delta", delta);
                    }
                    if (update.Tool is not null) call = update.Tool;
                }
                if (call is null) break;

                var result = call.Name == "utc_time"
                    ? DateTimeOffset.UtcNow.ToString("O")
                    : "Unknown tool.";
                context.Add(new AgentMessage("assistant", step.ToString(), call));
                context.Add(new AgentMessage("tool", result, call));
                yield return new AgentEvent("tool", call.Name + " · " + result);
            }

            if (response.Length == 0)
                throw new InvalidOperationException("The model returned no text.");
            history.Add(new AgentMessage("assistant", response.ToString()));
            await store.SaveAsync(session with { Messages = history.ToArray(), UpdatedAt = DateTimeOffset.UtcNow }, ct);
            admission?.Exit(admittedProvider);
            admittedProvider = null;
            yield return new AgentEvent("done");
        }
        finally
        {
            if (admittedProvider is not null) admission?.Exit(admittedProvider);
            active.TryRemove(id, out _);
        }
    }

    private void Enter(Guid id)
    {
        if (!active.TryAdd(id, 0)) throw new SessionBusyException();
    }
}

public sealed class SessionBusyException : Exception
{
    public SessionBusyException() : base("This session already has an active operation.") { }
}

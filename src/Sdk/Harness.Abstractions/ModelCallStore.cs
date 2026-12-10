using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

/// <summary>Independent usage evidence, containing no prompt or response text. Call.Id is authoritative.</summary>
public sealed record ModelCallEntry(Guid SessionId, Guid? RunId, Guid? ContextOperationId,
    string HarnessId, ModelCall Call, long Revision, DateTimeOffset ObservedAt)
{
    public int SchemaVersion { get; init; } = 1;
}

public interface IModelCallStore
{
    Task<ModelCallEntry[]> ListAsync(Guid? sessionId = null, CancellationToken ct = default);
    /// <summary>Atomically keeps the higher revision. Equal or older revisions are idempotent no-ops.</summary>
    Task UpsertAsync(ModelCallEntry entry, CancellationToken ct = default);
}

public sealed class ModelCallPersistenceException(Exception inner)
    : AgentExecutionException("model_call_ledger_write")
{
    public Exception StorageError { get; } = inner;
}

public static class ModelCallUpdates
{
    public static ModelCallEntry WithoutContent(ModelCallEntry entry) => entry with
    {
        Call = entry.Call with { ContextProjection = entry.Call.ContextProjection is { } projection
            ? projection with { SystemPreview = null, Messages = projection.Messages.Select(message => message with { Preview = "" }).ToArray() }
            : null }
    };

    public static bool IsNewer(ModelCallEntry entry, ModelCallEntry? current)
    {
        if (entry.SchemaVersion != 1 || entry.Call.Id == Guid.Empty || entry.SessionId == Guid.Empty || entry.Revision < 0)
            throw new ArgumentException("Invalid model call identity or revision.");
        if (current is not null && (current.SessionId != entry.SessionId || current.RunId != entry.RunId ||
            current.ContextOperationId != entry.ContextOperationId || current.Call.StartedAt != entry.Call.StartedAt))
            throw new InvalidOperationException("Model call ownership is immutable.");
        return current is null || entry.Revision > current.Revision;
    }
}

using System.Collections.Concurrent;
using System.Text.Json;

namespace MinGo.Agents.Harness;

public sealed class InMemoryModelCallStore : IModelCallStore
{
    private readonly Dictionary<Guid, ModelCallEntry> entries = [];
    public Task<ModelCallEntry[]> ListAsync(Guid? sessionId = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (entries) return Task.FromResult(entries.Values.Where(e => sessionId is null || e.SessionId == sessionId).ToArray());
    }
    public Task UpsertAsync(ModelCallEntry entry, CancellationToken ct = default)
    {
        entry = ModelCallUpdates.WithoutContent(entry);
        ct.ThrowIfCancellationRequested();
        lock (entries) if (ModelCallUpdates.IsNewer(entry, entries.GetValueOrDefault(entry.Call.Id))) entries[entry.Call.Id] = entry;
        return Task.CompletedTask;
    }
}

/// <summary>One atomic, flushed snapshot per call. A directory has one owning host process.</summary>
public sealed class FileModelCallStore : IModelCallStore
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly string directory;
    private readonly SemaphoreSlim gate;
    public FileModelCallStore(string directory)
    {
        this.directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        Directory.CreateDirectory(this.directory);
        gate = Gates.GetOrAdd(this.directory, _ => new(1));
    }
    public async Task<ModelCallEntry[]> ListAsync(Guid? sessionId = null, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            var entries = new List<ModelCallEntry>();
            foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
                if (Guid.TryParse(Path.GetFileNameWithoutExtension(path), out _))
                {
                    var entry = await ReadAsync(path, ct);
                    if (sessionId is null || entry.SessionId == sessionId) entries.Add(entry);
                }
            return entries.ToArray();
        }
        finally { gate.Release(); }
    }
    private static async Task<ModelCallEntry> ReadAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var entry = await JsonSerializer.DeserializeAsync<ModelCallEntry>(stream, cancellationToken: ct)
            ?? throw new InvalidDataException("Invalid model call ledger entry.");
        ModelCallUpdates.IsNewer(entry, null);
        if (!Guid.TryParse(Path.GetFileNameWithoutExtension(path), out var id) || entry.Call.Id != id)
            throw new InvalidDataException("Model call ledger filename does not match its identity.");
        return entry;
    }
    public async Task UpsertAsync(ModelCallEntry entry, CancellationToken ct = default)
    {
        entry = ModelCallUpdates.WithoutContent(entry);
        await gate.WaitAsync(ct);
        var temporary = Path.Combine(directory, Guid.NewGuid() + ".tmp");
        try
        {
            var path = Path.Combine(directory, entry.Call.Id + ".json");
            var current = File.Exists(path) ? await ReadAsync(path, ct) : null;
            if (!ModelCallUpdates.IsNewer(entry, current)) return;
            await using (var stream = File.Create(temporary))
            {
                await JsonSerializer.SerializeAsync(stream, entry, cancellationToken: ct);
                stream.Flush(flushToDisk: true);
            }
            for (var attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try { File.Move(temporary, path, overwrite: true); break; }
                catch (Exception error) when (OperatingSystem.IsWindows() && attempt < 7 &&
                    error is IOException or UnauthorizedAccessException && (error.HResult & 0xffff) is 5 or 32 or 33)
                { await Task.Delay(25 * (attempt + 1), ct); }
            }
        }
        finally { try { File.Delete(temporary); } finally { gate.Release(); } }
    }
}

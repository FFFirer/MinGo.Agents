using System.Text.Json;

namespace MinGo.Agents.Harness;

/// <summary>Atomic file snapshots with optimistic revision checks. A directory has one owning host process; store instances
/// sharing a directory must share the injected gate to serialize commits, while other instances or processes are not coordinated.</summary>
public sealed class FileSessionStore : ISessionStore
{
    private readonly string directory;
    private readonly SemaphoreSlim gate;

    public FileSessionStore(string directory) : this(directory, null) { }
    public FileSessionStore(string directory, SemaphoreSlim? gate)
    {
        this.directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(this.directory);
        this.gate = gate ?? new(1);
    }

    public async Task<AgentSession[]> ListAsync(CancellationToken ct)
    {
        var sessions = new List<AgentSession>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            if (Guid.TryParse(Path.GetFileNameWithoutExtension(file), out var id)
                && await GetAsync(id, ct) is { } session)
                sessions.Add(session);
        }
        return sessions.OrderByDescending(s => s.UpdatedAt).ToArray();
    }

    public async Task<AgentSession?> GetAsync(Guid id, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return await ReadAsync(id, ct); }
        finally { gate.Release(); }
    }

    private async Task<AgentSession?> ReadAsync(Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            await using var stream = new FileStream(SessionPath(id), FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
            return await SessionSnapshot.ReadAsync(stream, ct);
        }
        catch (FileNotFoundException) { return null; }
    }

    public async Task<AgentSession> CommitAsync(AgentSession session, long? expectedRevision, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        var temporary = Path.Combine(directory, Guid.NewGuid() + ".tmp");
        try
        {
            var current = await ReadAsync(session.Id, ct);
            session = SessionCommit.Next(session, expectedRevision, current?.Revision);
            await using (var stream = File.Create(temporary))
            {
                await JsonSerializer.SerializeAsync(stream, SessionSnapshot.Encode(session), cancellationToken: ct);
                stream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            for (var attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try { File.Move(temporary, SessionPath(session.Id), overwrite: true); break; }
                catch (Exception error) when (OperatingSystem.IsWindows() && attempt < 7 &&
                    error is IOException or UnauthorizedAccessException && (error.HResult & 0xffff) is 5 or 32 or 33)
                {
                    // A reader without delete sharing (including file scanners) can briefly block
                    // Windows atomic replacement. Retry only this prepared snapshot, never execution.
                    await Task.Delay(TimeSpan.FromMilliseconds(25 * (attempt + 1)), ct);
                }
            }
            return session;
        }
        finally
        {
            try { File.Delete(temporary); }
            finally { gate.Release(); }
        }
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var path = SessionPath(id);
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        finally { gate.Release(); }
    }

    private string SessionPath(Guid id) => Path.Combine(directory, id + ".json");
}

public sealed class InMemorySessionStore : ISessionStore
{
    private readonly Dictionary<Guid, byte[]> sessions = [];
    private readonly object gate = new();

    public Task<AgentSession[]> ListAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
            return Task.FromResult(sessions.Values.Select(Read).OrderByDescending(s => s.UpdatedAt).ToArray());
    }

    public Task<AgentSession?> GetAsync(Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
            return Task.FromResult(sessions.TryGetValue(id, out var data) ? Read(data) : null);
    }

    public Task<AgentSession> CommitAsync(AgentSession session, long? expectedRevision, CancellationToken ct)
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            var current = sessions.TryGetValue(session.Id, out var data) ? Read(data) : null;
            var next = SessionCommit.Next(session, expectedRevision, current?.Revision);
            var serialized = JsonSerializer.SerializeToUtf8Bytes(next);
            ct.ThrowIfCancellationRequested();
            sessions[session.Id] = serialized;
            return Task.FromResult(next);
        }
    }

    public Task<bool> DeleteAsync(Guid id, CancellationToken ct)
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(sessions.Remove(id));
        }
    }

    private static AgentSession Read(byte[] data) => JsonSerializer.Deserialize<AgentSession>(data)!;
}

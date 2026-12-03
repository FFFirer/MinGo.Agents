using System.Text.Json;

namespace MinGo.Agents.Harness;

public interface ISessionStore
{
    Task<AgentSession[]> ListAsync(CancellationToken ct);
    Task<AgentSession?> GetAsync(Guid id, CancellationToken ct);
    Task SaveAsync(AgentSession session, CancellationToken ct);
    Task<bool> DeleteAsync(Guid id, CancellationToken ct);
}

public sealed class FileSessionStore : ISessionStore
{
    private readonly string directory;

    public FileSessionStore(string directory)
    {
        this.directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(this.directory);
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
        try
        {
            await using var stream = new FileStream(SessionPath(id), FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
            return await JsonSerializer.DeserializeAsync<AgentSession>(stream, cancellationToken: ct);
        }
        catch (FileNotFoundException) { return null; }
    }

    public async Task SaveAsync(AgentSession session, CancellationToken ct)
    {
        var temporary = Path.Combine(directory, Guid.NewGuid() + ".tmp");
        try
        {
            await using (var stream = File.Create(temporary))
                await JsonSerializer.SerializeAsync(stream, session, cancellationToken: ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, SessionPath(session.Id), overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public Task<bool> DeleteAsync(Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = SessionPath(id);
        if (!File.Exists(path)) return Task.FromResult(false);
        File.Delete(path);
        return Task.FromResult(true);
    }

    private string SessionPath(Guid id) => Path.Combine(directory, id + ".json");
}

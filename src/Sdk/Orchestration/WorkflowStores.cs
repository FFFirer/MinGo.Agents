using System.Collections.Concurrent;
using System.Text.Json;

namespace MinGo.Agents.Orchestration;

public interface IWorkflowStore
{
    Task<WorkflowSnapshot?> GetAsync(Guid id, CancellationToken ct);
    /// <summary>Atomically saves a snapshot. Null requires a new workflow; otherwise the revision must match.</summary>
    Task<WorkflowSnapshot> CommitAsync(WorkflowSnapshot snapshot, long? expectedRevision, CancellationToken ct);
}

public sealed class WorkflowRevisionConflictException(Guid id) : InvalidOperationException($"Workflow {id} was changed concurrently.");

internal static class WorkflowCommit
{
    public static WorkflowSnapshot Next(WorkflowSnapshot value, long? expected, long? actual)
    {
        if (expected != actual) throw new WorkflowRevisionConflictException(value.Id);
        return value with { Revision = checked((actual ?? 0) + 1) };
    }
}

public sealed class InMemoryWorkflowStore : IWorkflowStore
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, byte[]> snapshots = [];

    public Task<WorkflowSnapshot?> GetAsync(Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate) return Task.FromResult(snapshots.TryGetValue(id, out var data)
            ? JsonSerializer.Deserialize<WorkflowSnapshot>(data) : null);
    }

    public Task<WorkflowSnapshot> CommitAsync(WorkflowSnapshot snapshot, long? expectedRevision, CancellationToken ct)
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            var current = snapshots.TryGetValue(snapshot.Id, out var data) ? JsonSerializer.Deserialize<WorkflowSnapshot>(data) : null;
            var next = WorkflowCommit.Next(snapshot, expectedRevision, current?.Revision);
            var serialized = JsonSerializer.SerializeToUtf8Bytes(next);
            ct.ThrowIfCancellationRequested();
            snapshots[snapshot.Id] = serialized;
            return Task.FromResult(JsonSerializer.Deserialize<WorkflowSnapshot>(serialized)!);
        }
    }
}

/// <summary>Atomic file snapshots with revision checks shared by store instances in this process.</summary>
public sealed class FileWorkflowStore : IWorkflowStore
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly string directory;
    private readonly SemaphoreSlim gate;

    public FileWorkflowStore(string directory)
    {
        this.directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        gate = Gates.GetOrAdd(this.directory, _ => new(1));
    }

    public async Task<WorkflowSnapshot?> GetAsync(Guid id, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return await ReadAsync(id, ct); }
        finally { gate.Release(); }
    }

    private async Task<WorkflowSnapshot?> ReadAsync(Guid id, CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(PathFor(id), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return await JsonSerializer.DeserializeAsync<WorkflowSnapshot>(stream, cancellationToken: ct);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public async Task<WorkflowSnapshot> CommitAsync(WorkflowSnapshot snapshot, long? expectedRevision, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        var temporary = PathFor(snapshot.Id) + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var current = await ReadAsync(snapshot.Id, ct);
            var next = WorkflowCommit.Next(snapshot, expectedRevision, current?.Revision);
            var data = JsonSerializer.SerializeToUtf8Bytes(next);
            Directory.CreateDirectory(directory);
            await using (var stream = File.Create(temporary))
            {
                await stream.WriteAsync(data, ct);
                stream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            for (var attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try { File.Move(temporary, PathFor(snapshot.Id), overwrite: true); break; }
                catch (Exception error) when (OperatingSystem.IsWindows() && attempt < 7 &&
                    error is IOException or UnauthorizedAccessException && (error.HResult & 0xffff) is 5 or 32 or 33)
                {
                    // Retry only atomic replacement of the same prepared snapshot, not workflow steps.
                    await Task.Delay(TimeSpan.FromMilliseconds(25 * (attempt + 1)), ct);
                }
            }
            return JsonSerializer.Deserialize<WorkflowSnapshot>(data)!;
        }
        finally
        {
            try { File.Delete(temporary); }
            finally { gate.Release(); }
        }
    }

    private string PathFor(Guid id) => Path.Combine(directory, $"{id:N}.json");
}

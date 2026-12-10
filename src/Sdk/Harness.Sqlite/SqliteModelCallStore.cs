using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MinGo.Agents.Harness;

public sealed class SqliteModelCallStore : IModelCallStore
{
    private readonly string connectionString;
    static SqliteModelCallStore() => SQLitePCL.Batteries_V2.Init();
    public SqliteModelCallStore(string path)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using var connection = Open(default);
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS model_calls (
                id TEXT PRIMARY KEY NOT NULL, session_id TEXT NOT NULL,
                revision INTEGER NOT NULL, snapshot TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS model_calls_session ON model_calls(session_id);
            """;
        command.ExecuteNonQuery();
    }
    public Task<ModelCallEntry[]> ListAsync(Guid? sessionId = null, CancellationToken ct = default)
    {
        using var connection = Open(ct);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT snapshot FROM model_calls" + (sessionId is null ? "" : " WHERE session_id = $session");
        if (sessionId is { } id) command.Parameters.AddWithValue("$session", id.ToString("D"));
        using var reader = command.ExecuteReader();
        var entries = new List<ModelCallEntry>();
        while (reader.Read()) { ct.ThrowIfCancellationRequested(); entries.Add(Read(reader.GetString(0))); }
        return Task.FromResult(entries.ToArray());
    }
    public Task UpsertAsync(ModelCallEntry entry, CancellationToken ct = default)
    {
        entry = ModelCallUpdates.WithoutContent(entry);
        using var connection = Open(ct);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT snapshot FROM model_calls WHERE id = $id";
        command.Parameters.AddWithValue("$id", entry.Call.Id.ToString("D"));
        var current = command.ExecuteScalar() is string data ? Read(data) : null;
        if (!ModelCallUpdates.IsNewer(entry, current)) return Task.CompletedTask;
        command.CommandText = """
            INSERT INTO model_calls (id, session_id, revision, snapshot) VALUES ($id, $session, $revision, $snapshot)
            ON CONFLICT(id) DO UPDATE SET revision = excluded.revision, snapshot = excluded.snapshot;
            """;
        command.Parameters.AddWithValue("$session", entry.SessionId.ToString("D"));
        command.Parameters.AddWithValue("$revision", entry.Revision);
        command.Parameters.AddWithValue("$snapshot", JsonSerializer.Serialize(entry));
        command.ExecuteNonQuery();
        ct.ThrowIfCancellationRequested();
        transaction.Commit();
        return Task.CompletedTask;
    }
    private SqliteConnection Open(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA synchronous = FULL";
            command.ExecuteNonQuery();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }
    private static ModelCallEntry Read(string data)
    {
        var entry = JsonSerializer.Deserialize<ModelCallEntry>(data)
            ?? throw new InvalidDataException("Invalid model call ledger entry.");
        ModelCallUpdates.IsNewer(entry, null);
        return entry;
    }
}

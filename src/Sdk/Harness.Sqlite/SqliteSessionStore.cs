using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MinGo.Agents.Harness;

public sealed class SqliteSessionStore : ISessionStore
{
    private readonly string connectionString;

    static SqliteSessionStore() => SQLitePCL.Batteries_V2.Init();

    public SqliteSessionStore(string path)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using var connection = Open(default);
        using var schema = Command(connection, null, """
            CREATE TABLE IF NOT EXISTS sessions (
                id TEXT PRIMARY KEY NOT NULL,
                revision INTEGER NOT NULL,
                snapshot TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS json_imports (id TEXT PRIMARY KEY NOT NULL);
            """);
        schema.ExecuteNonQuery();
    }

    public Task<AgentSession[]> ListAsync(CancellationToken ct)
    {
        using var connection = Open(ct);
        using var command = Command(connection, null, "SELECT snapshot FROM sessions");
        using var reader = command.ExecuteReader();
        var sessions = new List<AgentSession>();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            sessions.Add(Read(reader.GetString(0)));
        }
        return Task.FromResult(sessions.OrderByDescending(session => session.UpdatedAt).ToArray());
    }

    public Task<AgentSession?> GetAsync(Guid id, CancellationToken ct)
    {
        using var connection = Open(ct);
        using var command = Command(connection, null, "SELECT snapshot FROM sessions WHERE id = $id", id);
        return Task.FromResult(command.ExecuteScalar() is string data ? Read(data) : null);
    }

    public Task<AgentSession> CommitAsync(AgentSession session, long? expectedRevision, CancellationToken ct)
    {
        using var connection = Open(ct);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var revision = Command(connection, transaction, "SELECT revision FROM sessions WHERE id = $id", session.Id);
        var next = SessionCommit.Next(session, expectedRevision, (long?)revision.ExecuteScalar());
        Write(connection, transaction, next);
        ct.ThrowIfCancellationRequested();
        transaction.Commit();
        return Task.FromResult(next);
    }

    public Task<bool> DeleteAsync(Guid id, CancellationToken ct)
    {
        using var connection = Open(ct);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = Command(connection, transaction, "DELETE FROM sessions WHERE id = $id", id);
        var deleted = command.ExecuteNonQuery() != 0;
        ct.ThrowIfCancellationRequested();
        transaction.Commit();
        return Task.FromResult(deleted);
    }

    /// <summary>Imports an offline JSON directory, preserving revision and historical call identifiers.</summary>
    public async Task<int> ImportJsonAsync(string directory, CancellationToken ct = default)
    {
        var imported = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParse(Path.GetFileNameWithoutExtension(file), out var id)) continue;
            await using var stream = File.OpenRead(file);
            var session = await JsonSerializer.DeserializeAsync<AgentSession>(stream, cancellationToken: ct);
            if (session is null || session.Id != id || session.Revision < 0)
                throw new InvalidDataException($"Invalid session snapshot: {file}");

            using var connection = Open(ct);
            using var transaction = connection.BeginTransaction(deferred: false);
            using var mark = Command(connection, transaction,
                "INSERT INTO json_imports (id) VALUES ($id) ON CONFLICT(id) DO NOTHING", id);
            if (mark.ExecuteNonQuery() == 0) continue;
            using var existing = Command(connection, transaction, "SELECT 1 FROM sessions WHERE id = $id", id);
            if (existing.ExecuteScalar() is not null)
                throw new InvalidOperationException($"Session {id} already exists in the destination.");
            Write(connection, transaction, session);
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
            imported++;
        }
        return imported;
    }

    private SqliteConnection Open(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            using var settings = Command(connection, null, "PRAGMA synchronous = FULL");
            settings.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void Write(SqliteConnection connection, SqliteTransaction transaction, AgentSession session)
    {
        using var command = Command(connection, transaction, """
            INSERT INTO sessions (id, revision, snapshot) VALUES ($id, $revision, $snapshot)
            ON CONFLICT(id) DO UPDATE SET revision = excluded.revision, snapshot = excluded.snapshot
            """, session.Id);
        command.Parameters.AddWithValue("$revision", session.Revision);
        command.Parameters.AddWithValue("$snapshot", JsonSerializer.Serialize(session));
        command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, Guid? id = null)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        if (id is { } value) command.Parameters.AddWithValue("$id", value.ToString("D"));
        return command;
    }

    private static AgentSession Read(string data) =>
        JsonSerializer.Deserialize<AgentSession>(data) ?? throw new InvalidDataException("Missing session snapshot.");
}

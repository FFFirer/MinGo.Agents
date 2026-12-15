using System.Text.Json;

namespace MinGo.Agents.Harness;

/// <summary>Old readers require Plan and HarnessId at the root. An envelope prevents silent loss of receipts on downgrade.</summary>
public static class SessionSnapshot
{
    public static object Encode(AgentSession session) => session.Runs.Any(r => r.Interactions.Length > 0)
        ? new { SnapshotVersion = 2, Session = session } : session;

    public static AgentSession Decode(JsonElement root)
    {
        if (root.TryGetProperty("SnapshotVersion", out var version))
        {
            if (version.GetInt32() != 2) throw new InvalidDataException("Unsupported session snapshot version.");
            root = root.GetProperty("Session");
        }
        return root.Deserialize<AgentSession>() ?? throw new InvalidDataException("Missing session snapshot.");
    }

    public static async Task<AgentSession> ReadAsync(Stream stream, CancellationToken ct)
    {
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return Decode(document.RootElement);
    }
}

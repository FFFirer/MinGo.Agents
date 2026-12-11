using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MinGo.Agents.Harness;
using MinGo.Agents.Invocation;

namespace MinGo.Agents.Hosting;

/// <summary>Only execution facts become evidence. A model may declare waiting/blocked or cite 'tools', but cannot invent receipts.</summary>
public static class InvocationTaskProjection
{
    public static InvocationStatus FromLocal(AgentRun run, InvocationStatus status)
    {
        var facts = run.Tools.Where(tool => tool.Status == "completed" && tool.StartedAt is not null)
            .Select(tool => new InvocationEvidence(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tool.OperationId))),
                "tool", run.Id, "tool:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tool.OperationId))), tool.Call.Name + " completed")).ToArray();
        InvocationTaskResult? result = null;
        if (status.State == "completed" && run.Output is { Length: <= 100000 } output)
        {
            try
            {
                using var json = JsonDocument.Parse(output);
                if (json.RootElement.TryGetProperty("task", out var task) && task.TryGetProperty("state", out var state))
                {
                    var value = state.GetString();
                    if (value is "completed" or "waiting_for_user" or "waiting_external" or "blocked")
                    {
                        var cited = task.TryGetProperty("evidence", out var evidence) && evidence.ValueKind == JsonValueKind.Array
                            ? evidence.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()).ToArray() : [];
                        result = new(value, task.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.String ? summary.GetString() : null,
                            facts.Where(fact => cited.Contains("tools") || cited.Contains(fact.Reference)).ToArray());
                    }
                }
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException) { }
        }
        return status with { Evidence = facts, TaskResult = result };
    }
}

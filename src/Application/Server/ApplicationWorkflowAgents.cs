using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MinGo.Agents.Harness;
using MinGo.Agents.Hosting;
using MinGo.Agents.Orchestration;

internal sealed class ApplicationWorkflowAgents(RunHost host, AgentRuntime runtime, SessionAgentInvocation invocation) : IWorkflowAgentCatalog
{
    public async Task<WorkflowParticipant?> ResolveAsync(string id, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var sessionId) || await host.GetAsync(sessionId, ct) is not { } session) return null;
        var caps = invocation.CapabilitiesFor(session);
        string? execution;
        try { execution = await runtime.GetExecutionIdentityAsync(session.Id, ct); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or KeyNotFoundException) { return null; }
        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            Adapter = "session-workflow-v1", session.Id,
            Execution = execution, Capabilities = caps
        }))));
        return new(new(id, session.Title, session.Remote is null ? "local" : "remote", session.Remote?.Version ?? session.Plan.Version.ToString(), identity, session.Id, caps), invocation);
    }
    public async Task<WorkflowAgent[]> ListAsync(CancellationToken ct) => (await Task.WhenAll((await host.ListAsync(ct))
        .Select(async session => (await ResolveAsync(session.Id.ToString("D"), ct))?.Agent))).OfType<WorkflowAgent>().ToArray();
}

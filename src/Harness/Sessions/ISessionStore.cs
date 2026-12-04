namespace MinGo.Agents.Harness;

public interface ISessionStore
{
    Task<AgentSession[]> ListAsync(CancellationToken ct);
    Task<AgentSession?> GetAsync(Guid id, CancellationToken ct);
    Task SaveAsync(AgentSession session, CancellationToken ct);
    Task<bool> DeleteAsync(Guid id, CancellationToken ct);
}

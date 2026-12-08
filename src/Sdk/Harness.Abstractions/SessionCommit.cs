namespace MinGo.Agents.Harness;

public static class SessionCommit
{
    public static AgentSession Next(AgentSession session, long? expected, long? actual)
    {
        if (expected != actual) throw new SessionRevisionConflictException(session.Id, expected, actual);
        return session with { Revision = checked((actual ?? 0) + 1) };
    }
}

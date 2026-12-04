namespace MinGo.Agents.Core;

internal static class ProtocolMessage
{
    public static IReadOnlyList<ToolCall> GetToolCalls(this AgentMessage message) =>
        message.Calls ?? (message.Call is { } call ? [call] : []);
}

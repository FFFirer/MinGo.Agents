namespace MinGo.Agents.Core;

public sealed record HarnessPreset(string Id, string Name, string Instructions,
    IReadOnlyList<string> ToolNames, int MaxToolRounds)
{
    public static IReadOnlyList<HarnessPreset> BuiltIn { get; } = Array.AsReadOnly(new[]
    {
        new HarnessPreset("research", "Research",
            "Research the question using available evidence. Cite sources you actually inspected, distinguish findings from inference, and disclose gaps. If retrieval tools are unavailable, say so and do not claim to have searched.",
            Array.AsReadOnly(new[] { "web_search", "web_fetch", "workspace_list", "workspace_search", "workspace_read" }), 8),
        new HarnessPreset("coding", "Coding",
            "Inspect the project before proposing changes. Keep edits focused, and report actual changes and verification results. If workspace or verification tools are unavailable, state what you could not inspect, modify, or verify.",
            Array.AsReadOnly(new[] { "workspace_list", "workspace_search", "workspace_read", "workspace_edit", "workspace_check" }), 12)
    });
}

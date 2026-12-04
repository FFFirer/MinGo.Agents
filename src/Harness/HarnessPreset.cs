namespace MinGo.Agents.Harness;

public sealed record HarnessPreset(string Id, string Name, string Instructions,
    IReadOnlyList<string> ToolNames, int MaxToolRounds)
{
    public bool ReplayToolMessages { get; init; }
    public int Version { get; init; } = 1;
    public IReadOnlyList<string> RequiredTools { get; init; } = [];
    public IReadOnlyList<HarnessStage> Stages { get; init; } = [];

    private static readonly IReadOnlyList<string> ResearchTools = Array.AsReadOnly(new[]
        { "web_search", "web_fetch", "workspace_list", "workspace_search", "workspace_read" });

    public static IReadOnlyList<HarnessPreset> BuiltIn { get; } = Array.AsReadOnly(new[]
    {
        new HarnessPreset("research", "Research",
            "Research the question using available evidence. Cite sources you actually inspected, distinguish findings from inference, and disclose gaps. If retrieval tools are unavailable, say so and do not claim to have searched.",
            ResearchTools, 8),
        new HarnessPreset("research-brief", "Research Brief",
            "Answer using inspected evidence. Distinguish findings from inference and disclose gaps.",
            ResearchTools, 8)
        {
            Stages = Array.AsReadOnly(new HarnessStage[]
            {
                new("evidence", "收集证据", "Gather evidence for the request. Return notes with source URLs, findings and gaps.",
                    ResearchTools, 8),
                new("brief", "撰写简报", "Write the final brief from the evidence notes. Cite only sources supported by the notes.",
                    [], 0)
            })
        },
        new HarnessPreset("coding", "Coding",
            "Inspect the project before proposing changes. Keep edits focused, and report actual changes and verification results. If workspace or verification tools are unavailable, state what you could not inspect, modify, or verify.",
            Array.AsReadOnly(new[] { "workspace_list", "workspace_search", "workspace_read", "workspace_edit", "workspace_check" }), 12)
    });
}

public sealed record HarnessStage(string Id, string Name, string Instructions,
    IReadOnlyList<string> ToolNames, int MaxToolRounds)
{
    public IReadOnlyList<string>? InputsFromStages { get; init; }
}

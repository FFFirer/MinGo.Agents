using MinGo.Agents.Harness;
using MinGo.Agents.Tools;

internal sealed class ApplicationHarnesses(bool mcpEnabled) : IHarnessModule
{
    private static readonly IReadOnlyList<string> ResearchTools = Array.AsReadOnly(new[]
        { "request_user_input", "web_search", "web_fetch", WorkspaceTools.ListToolName, WorkspaceTools.SearchToolName, WorkspaceTools.ReadToolName });

    public const string DefaultId = "general";

    public void Configure(HarnessBuilder builder)
    {
        foreach (var definition in new HarnessDefinition[]
            {
                new HarnessDefinition(DefaultId, "通用", "", mcpEnabled
                    ? ["request_user_input", "utc_time", "web_search", "web_fetch", McpReadOnlyTool.Name]
                    : ["request_user_input", "utc_time", "web_search", "web_fetch"], 8),
                new HarnessDefinition("research", "Research",
                    "Research the question using available evidence. Cite sources you actually inspected, distinguish findings from inference, and disclose gaps. If retrieval tools are unavailable, say so and do not claim to have searched.",
                    ResearchTools, 8),
                new HarnessDefinition("research-brief", "Research Brief",
                    "Answer using inspected evidence. Distinguish findings from inference and disclose gaps.",
                    ResearchTools, 8)
                {
                    Stages = Array.AsReadOnly(new HarnessStage[]
                    {
                        new("evidence", "收集证据", "Gather evidence for the request. Return notes with source URLs, findings and gaps.",
                            ResearchTools, 8),
                        new("brief", "撰写简报", "Write the final brief from the evidence notes. Cite only sources supported by the notes.",
                            [], 0) { InputsFromStages = ["evidence"] }
                    })
                },
                new HarnessDefinition("coding", "Coding",
                    "Inspect the project before proposing changes. Use listing and search offsets and line ranges to inspect large files. Edit with the revision from the read. Report checks using their exit status and read additional output by outputId when needed. Keep edits focused. If workspace or verification tools are unavailable, state what you could not inspect, modify, or verify.",
                    Array.AsReadOnly(new[] { "request_user_input", WorkspaceTools.ListToolName, WorkspaceTools.SearchToolName, WorkspaceTools.ReadToolName, WorkspaceTools.EditToolName, WorkspaceTools.CheckToolName, WorkspaceTools.CommandToolName, WorkspaceTools.CheckOutputToolName }), 12)
        })
            builder.AddPreset(definition);
    }
}

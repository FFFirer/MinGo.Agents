namespace MinGo.Agents.Harness;

public sealed record HarnessDefinition(string Id, string Name, string Instructions,
    IReadOnlyList<string> ToolNames, int MaxToolRounds)
{
    public bool IncludeGeneralTools { get; init; } = Id == "general";
    public bool ReplayToolMessages { get; init; }
    public int Version { get; init; } = 1;
    public IReadOnlyList<string> RequiredTools { get; init; } = [];
    public IReadOnlyList<HarnessStage> Stages { get; init; } = [];
}

public sealed record HarnessStage(string Id, string Name, string Instructions,
    IReadOnlyList<string> ToolNames, int MaxToolRounds)
{
    public IReadOnlyList<string>? InputsFromStages { get; init; }
}

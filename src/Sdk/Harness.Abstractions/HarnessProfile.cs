using System.Text.Json;
using System.Text.Json.Serialization;

namespace MinGo.Agents.Harness;

public sealed record HarnessProfileReference(string Id, string Version);
public sealed record HarnessProfileComponent(string Id, string Version)
{
    public JsonElement Parameters { get; init; } = JsonSerializer.SerializeToElement(new { });
    public IReadOnlyList<string> Before { get; init; } = [];
    public IReadOnlyList<string> After { get; init; } = [];
}
public sealed record HarnessInstructionFile(string Id, string Version, string Path);
public sealed record HarnessInstructionSnapshot(string Id, string Version, string Content, string Hash);
public sealed record HarnessProfile
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public int Version { get; init; } = 1;
    public string Instructions { get; init; } = "";
    public IReadOnlyList<HarnessProfileReference> Tools { get; init; } = [];
    public IReadOnlyList<HarnessProfileReference> Models { get; init; } = [];
    public string? DefaultModel { get; init; }
    public IReadOnlyList<HarnessProfileReference> Resources { get; init; } = [];
    public IReadOnlyList<HarnessProfileComponent> Components { get; init; } = [];
    public int MaxToolRounds { get; init; } = 8;
    public int? ContextTokens { get; init; }
    public int? OutputTokens { get; init; }
    public bool IncludeGeneralTools { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowSkillResources { get; init; }
    public IReadOnlyList<HarnessStage> Stages { get; init; } = [];
}
public sealed record HarnessProfileDocument
{
    public required int SchemaVersion { get; init; }
    public string? DefaultHarness { get; init; }
    public IReadOnlyList<HarnessInstructionFile> ResourceFiles { get; init; } = [];
    public IReadOnlyList<HarnessProfile> Profiles { get; init; } = [];
}
public sealed record HarnessProfileBinding(string ExecutionId, IReadOnlyList<HarnessProfileReference> Models,
    string? DefaultModel, int? ContextTokens, int? OutputTokens,
    IReadOnlyList<HarnessProfileComponent> Components, IReadOnlyList<HarnessInstructionSnapshot> Resources)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowSkillResources { get; init; }
}

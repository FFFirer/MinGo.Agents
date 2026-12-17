using System.Text.Json.Serialization;

namespace MinGo.Agents.Harness;

public sealed record SkillSelection(string Id, string Digest);
public sealed record SkillDescriptor(string Id, string Name, string Source, string Description, string Digest)
{
    public bool RequiresWorkspace { get; init; }
    public IReadOnlyList<string> RequiredTools { get; init; } = [];
    public string? UnavailableReason { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LibraryId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LibraryName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? RelativePath { get; init; }
    public bool Available => UnavailableReason is null;
}

/// <summary>Trusted run data. Only the descriptor may be returned by a public session query.</summary>
public sealed record SkillResource(string Path, string Text, string Digest);
public sealed record SkillSnapshot(SkillDescriptor Descriptor, string Text)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SkillResource>? Resources { get; init; }
}

/// <summary>List only visible skills. Resolve independently checks scope, enablement and digest
/// against the bytes used to create the snapshot. Recovery never consults this mutable source.</summary>
public interface ISkillSource
{
    IReadOnlyList<SkillDescriptor> List(AgentSession session);
    SkillSnapshot? Resolve(AgentSession session, SkillSelection selection);
}

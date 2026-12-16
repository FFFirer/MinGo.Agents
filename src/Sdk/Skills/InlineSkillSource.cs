using System.Security.Cryptography;
using System.Text;
using MinGo.Agents.Harness;

namespace MinGo.Agents.Skills;

public sealed record InlineSkill(string Name, string Description, string Text);

/// <summary>Immutable host-provided instructions, independent of files and workspace tools.</summary>
public sealed class InlineSkillSource : ISkillSource
{
    private readonly Dictionary<string, SkillSnapshot> skills = new(StringComparer.Ordinal);
    private readonly IReadOnlyList<SkillDescriptor> descriptors;

    public InlineSkillSource(IEnumerable<InlineSkill> definitions)
    {
        foreach (var skill in definitions)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(skill.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(skill.Description);
            ArgumentException.ThrowIfNullOrWhiteSpace(skill.Text);
            if (skill.Name.Length > 64 || skill.Name.Any(c => !(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
                || skill.Name.StartsWith('-') || skill.Name.EndsWith('-') || skill.Name.Contains("--") || skill.Description.Length > 1024)
                throw new ArgumentException("Invalid inline skill metadata.", nameof(definitions));
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(skill.Text)));
            var descriptor = new SkillDescriptor("inline:" + skill.Name, skill.Name, "inline", skill.Description, digest);
            skills.Add(descriptor.Id, new(descriptor, skill.Text));
        }
        descriptors = Array.AsReadOnly(skills.Values.Select(x => x.Descriptor).ToArray());
    }

    public IReadOnlyList<SkillDescriptor> Descriptors => descriptors;

    public IReadOnlyList<SkillDescriptor> List(AgentSession session) => Descriptors;

    public SkillSnapshot? Resolve(AgentSession session, SkillSelection selection) =>
        skills.TryGetValue(selection.Id, out var skill) && skill.Descriptor.Digest == selection.Digest ? skill : null;
}

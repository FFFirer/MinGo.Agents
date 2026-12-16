using System.Security.Cryptography;
using System.Text;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace MinGo.Agents.Skills;

/// <summary>A P0 text skill parsed from one bounded read of SKILL.md.</summary>
public sealed record SkillDocument(string Name, string Description, string Text, string Digest,
    bool RequiresWorkspace, IReadOnlyList<string> RequiredTools, string? AllowedTools, string? Compatibility)
{
    public const int MaxBytes = 128 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static bool IsValidName(string name) => name.Length is > 0 and <= 64 &&
        !name.StartsWith('-') && !name.EndsWith('-') && !name.Contains("--", StringComparison.Ordinal) &&
        name.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '-');

    public static SkillDocument Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxBytes) throw new SkillDocumentException("skill_too_large");
        string content;
        try { content = Utf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw new SkillDocumentException("skill_invalid_utf8"); }
        if (content.StartsWith('\uFEFF')) content = content[1..];
        if (content.Contains('\0')) throw new SkillDocumentException("skill_invalid_format");

        var first = content.IndexOf('\n');
        if (first < 0 || !IsDelimiter(content.AsSpan(0, first)))
            throw new SkillDocumentException("skill_invalid_yaml");
        var end = first + 1;
        while (end < content.Length)
        {
            var newline = content.IndexOf('\n', end);
            if (newline < 0) break;
            if (IsDelimiter(content.AsSpan(end, newline - end)))
                return ParseHeader(content[(first + 1)..end], content[(newline + 1)..], DigestOf(bytes));
            end = newline + 1;
        }
        throw new SkillDocumentException("skill_invalid_yaml");
    }

    public static string DigestOf(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static bool IsDelimiter(ReadOnlySpan<char> line) => line.TrimEnd('\r').SequenceEqual("---");

    private static SkillDocument ParseHeader(string header, string text, string digest)
    {
        var yaml = new YamlStream();
        try { yaml.Load(new BoundedParser(new StringReader(header))); }
        catch (YamlException) { throw new SkillDocumentException("skill_invalid_yaml"); }
        if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode map ||
            map.Children.Keys.Any(key => key is not YamlScalarNode))
            throw new SkillDocumentException("skill_invalid_yaml");
        var name = ReadScalar(map, "name");
        if (name is null || !IsValidName(name)) throw new SkillDocumentException("skill_invalid_name");
        var description = ReadScalar(map, "description")?.Trim();
        if (string.IsNullOrEmpty(description) || description.Length > 1024)
            throw new SkillDocumentException("skill_invalid_description");
        if (string.IsNullOrWhiteSpace(text)) throw new SkillDocumentException("skill_empty_body");

        var compatibility = ReadScalar(map, "compatibility");
        if (compatibility?.Length > 500) throw new SkillDocumentException("skill_invalid_metadata");
        var allowedTools = ReadScalar(map, "allowed-tools");
        var requiresWorkspace = false;
        string[] requiredTools = [];
        if (map.Children.TryGetValue(new YamlScalarNode("metadata"), out var node))
        {
            if (node is not YamlMappingNode metadata || metadata.Children.Any(pair =>
                pair.Key is not YamlScalarNode || pair.Value is not YamlScalarNode))
                throw new SkillDocumentException("skill_invalid_metadata");
            if (ReadScalar(metadata, "mingo-requires-workspace") is { } workspace &&
                !bool.TryParse(workspace, out requiresWorkspace))
                throw new SkillDocumentException("skill_invalid_metadata");
            requiredTools = ReadScalar(metadata, "mingo-required-tools")?.Split((char[]?)null,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
            if (requiredTools.Length > 32 || requiredTools.Any(tool => tool.Length > 128 ||
                tool.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.'))))
                throw new SkillDocumentException("skill_invalid_metadata");
        }
        return new(name, description, text, digest, requiresWorkspace,
            Array.AsReadOnly(requiredTools.Distinct(StringComparer.Ordinal).ToArray()), allowedTools, compatibility);
    }

    private static string? ReadScalar(YamlMappingNode map, string name)
    {
        if (!map.Children.TryGetValue(new YamlScalarNode(name), out var value)) return null;
        if (value is not YamlScalarNode { Value: { } text } scalar || scalar.Style == ScalarStyle.Plain &&
            (text.Length == 0 || text == "~" || text.Equals("null", StringComparison.OrdinalIgnoreCase)))
            throw new SkillDocumentException("skill_invalid_metadata");
        return text;
    }

    private sealed class BoundedParser(TextReader input) : IParser
    {
        private readonly Parser parser = new(input);
        private int events;
        private int depth;

        public ParsingEvent? Current => parser.Current;

        public bool MoveNext()
        {
            if (!parser.MoveNext()) return false;
            var current = parser.Current!;
            depth += current.NestingIncrease;
            if (++events > 2048 || depth > 12 || current is AnchorAlias or NodeEvent { Tag.IsEmpty: false })
                throw new SkillDocumentException("skill_invalid_yaml");
            return true;
        }
    }
}

public sealed class SkillDocumentException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

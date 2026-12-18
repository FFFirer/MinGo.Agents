using System.Text.Json;

namespace MinGo.Agents.Core;

/// <summary>Bounded reads of original results; references are scoped to the supplied execution context.</summary>
public static class ToolResultReader
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public const string Name = "read_tool_result";
    public const int PageSize = 4000;
    public static AgentTool Create(Func<IReadOnlyList<AgentMessage>> messages) => new(
        new(Name, "Read a saved tool result without executing it again. Offsets and limits are UTF-16 character counts.",
            JsonSerializer.SerializeToElement(new { type = "object", properties = new {
                reference = new { type = "string" }, offset = new { type = "integer", minimum = 0 },
                limit = new { type = "integer", minimum = 1, maximum = PageSize } }, required = new[] { "reference" } })),
        (args, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var reference = args.GetProperty("reference").GetString();
            var message = messages().LastOrDefault(m => m.Role == "tool" && m.Call is { } call &&
                (m.ResultReference ?? call.Id) == reference && call.Name != Name && call.Name != "read_skill_resource")
                ?? throw new ArgumentException("Tool result reference is unavailable in this context.");
            return ValueTask.FromResult(JsonSerializer.Serialize(Read(message.Text, reference!,
                args.TryGetProperty("offset", out var offset) ? offset.GetInt32() : 0,
                args.TryGetProperty("limit", out var limit) ? limit.GetInt32() : PageSize), Json));
        })
    {
        Semantics = new ToolSemantics { Kind = ToolKind.ResultReference }
    };

    public static ToolResultPage Read(string text, string reference, int offset = 0, int limit = PageSize)
    {
        if (offset < 0 || offset > text.Length || limit < 1 || limit > PageSize)
            throw new ArgumentOutOfRangeException(nameof(offset), "Invalid result range.");
        var length = Math.Min(limit, text.Length - offset);
        return new(reference, offset, text.Length, text.Substring(offset, length),
            offset + length < text.Length ? offset + length : null);
    }

    internal static AgentMessage Project(AgentMessage message, int limit) =>
        message.Role == "tool" && !message.IsResultPreview && message.Call?.Name != Name && message.Call?.Name != "read_skill_resource" && message.Text.Length > limit
            ? message with { IsResultPreview = true, Text = JsonSerializer.Serialize(Read(message.Text, message.ResultReference ?? message.Call!.Id, 0, limit), Json) +
                "\nUse read_tool_result with reference and nextOffset to read more." }
            : message;
}

public sealed record ToolResultPage(string Reference, int Offset, int TotalCharacters, string Text, int? NextOffset);

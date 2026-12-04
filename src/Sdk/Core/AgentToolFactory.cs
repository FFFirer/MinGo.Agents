using System.Text.Json;

namespace MinGo.Agents.Core;

public static class AgentToolFactory
{
    public static string Arg(JsonElement args, string name, bool allowEmpty = false) =>
        args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { } text && (allowEmpty || !string.IsNullOrWhiteSpace(text))
            ? text
            : throw new ArgumentException();

    public static AgentTool Tool(string name, string description,
        Func<JsonElement, CancellationToken, ValueTask<string>> execute, params string[] parameters) =>
        new(new(name, description, JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = parameters.ToDictionary(parameter => parameter, _ => new { type = "string" }),
            required = parameters,
            additionalProperties = false
        })), execute);
}

using System.Text.Json;
using MinGo.Agents.Core;

namespace MinGo.Agents.Providers;

internal static class UsageParser
{
    internal static long? Read(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var count) &&
        count.ValueKind == JsonValueKind.Number && count.TryGetInt64(out var result) && result >= 0 ? result : null;

    internal static JsonElement Child(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var child) ? child : default;

    internal static string? String(JsonElement value, string key)
    {
        var child = Child(value, key);
        return child.ValueKind == JsonValueKind.String ? child.GetString() : null;
    }

    internal static ModelUsage OpenAi(JsonElement value, string input, string output) =>
        new(Read(value, input), Read(value, output),
            Read(Child(value, input + "_details"), "cached_tokens") ?? Read(value, "prompt_cache_hit_tokens"),
            Read(Child(value, input + "_details"), "cache_write_tokens"),
            Read(Child(value, output + "_details"), "reasoning_tokens"));

    internal static ModelUsage Anthropic(JsonElement value)
    {
        var input = Read(value, "input_tokens");
        var read = Read(value, "cache_read_input_tokens");
        var write = Read(value, "cache_creation_input_tokens");
        return new(input + (read ?? 0) + (write ?? 0), Read(value, "output_tokens"), read, write);
    }
}

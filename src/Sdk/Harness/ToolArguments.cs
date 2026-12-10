using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MinGo.Agents.Harness;

internal static class ToolArguments
{
    // Unsupported assertions fail closed. Annotation keywords do not affect validation.
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "type", "properties", "required", "additionalProperties", "items", "enum", "const", "minimum", "maximum",
        "exclusiveMinimum", "exclusiveMaximum", "multipleOf", "minLength", "maxLength", "pattern", "minItems", "maxItems",
        "uniqueItems", "minProperties", "maxProperties", "allOf", "anyOf", "oneOf", "not", "$ref", "$defs", "definitions",
        "title", "description", "default", "examples", "$schema", "$id", "$comment", "format", "deprecated", "readOnly", "writeOnly"
    };
    internal static string Hash(string arguments)
    {
        using var document = JsonDocument.Parse(arguments);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) Write(document.RootElement, writer);
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }
    private static void Write(JsonElement value, Utf8JsonWriter writer)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var properties = value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
            if (properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length)
                throw new ArgumentException("Duplicate JSON properties are not allowed.");
            writer.WriteStartObject();
            foreach (var property in properties) { writer.WritePropertyName(property.Name); Write(property.Value, writer); }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray(); foreach (var item in value.EnumerateArray()) Write(item, writer); writer.WriteEndArray();
        }
        else value.WriteTo(writer);
    }
    internal static void Validate(JsonElement value, JsonElement schema)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new ArgumentException("Tool arguments must be an object.");
        _ = Hash(value.GetRawText());
        if (!Matches(value, schema, schema, 0, new())) throw new ArgumentException("Tool arguments do not match their schema.");
    }
    private sealed class Budget
    {
        private int remaining = 10000;
        internal void Spend() { if (--remaining < 0) throw new ArgumentException("Tool schema validation budget exceeded."); }
    }
    private static bool Matches(JsonElement value, JsonElement schema, JsonElement root, int depth, Budget budget)
    {
        budget.Spend();
        if (depth > 64) throw new ArgumentException("Tool schema nesting is too deep.");
        if (schema.ValueKind == JsonValueKind.True) return true;
        if (schema.ValueKind == JsonValueKind.False) return false;
        if (schema.ValueKind != JsonValueKind.Object) throw new ArgumentException("Invalid tool schema.");
        foreach (var property in schema.EnumerateObject())
            if (!Keywords.Contains(property.Name)) throw new ArgumentException($"Unsupported tool schema keyword '{property.Name}'.");
        if (schema.TryGetProperty("$ref", out var reference))
        {
            var path = reference.GetString()!;
            if (!path.StartsWith("#/", StringComparison.Ordinal)) throw new ArgumentException("Only local tool schema references are supported.");
            var resolved = root;
            foreach (var part in path[2..].Split('/')) resolved = resolved.GetProperty(part.Replace("~1", "/").Replace("~0", "~"));
            if (!Matches(value, resolved, root, depth + 1, budget)) return false;
        }
        if (schema.TryGetProperty("type", out var type) && !(type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray().Any(t => IsType(value, t.GetString())) : IsType(value, type.GetString()))) return false;
        if (schema.TryGetProperty("enum", out var choices) && !choices.EnumerateArray().Any(item => JsonElement.DeepEquals(item, value))) return false;
        if (schema.TryGetProperty("const", out var constant) && !JsonElement.DeepEquals(constant, value)) return false;
        foreach (var combinator in new[] { "allOf", "anyOf", "oneOf" })
            if (schema.TryGetProperty(combinator, out var alternatives))
            {
                var items = alternatives.EnumerateArray().ToArray();
                var count = items.Count(item => Matches(value, item, root, depth + 1, budget));
                if (combinator == "allOf" ? count != items.Length : combinator == "anyOf" ? count == 0 : count != 1) return false;
            }
        if (schema.TryGetProperty("not", out var not) && Matches(value, not, root, depth + 1, budget)) return false;
        if (value.ValueKind == JsonValueKind.Object)
        {
            var properties = value.EnumerateObject().ToArray();
            if (!Range(properties.Length, schema, "minProperties", "maxProperties")) return false;
            if (schema.TryGetProperty("required", out var required) && required.EnumerateArray().Any(name => !value.TryGetProperty(name.GetString()!, out _))) return false;
            schema.TryGetProperty("properties", out var definitions);
            foreach (var property in properties)
            {
                if (definitions.ValueKind == JsonValueKind.Object && definitions.TryGetProperty(property.Name, out var definition))
                { if (!Matches(property.Value, definition, root, depth + 1, budget)) return false; }
                else if (schema.TryGetProperty("additionalProperties", out var additional) && !Matches(property.Value, additional, root, depth + 1, budget)) return false;
            }
        }
        if (value.ValueKind == JsonValueKind.Array)
        {
            var items = value.EnumerateArray().ToArray();
            if (!Range(items.Length, schema, "minItems", "maxItems")) return false;
            if (schema.TryGetProperty("items", out var itemSchema) && items.Any(item => !Matches(item, itemSchema, root, depth + 1, budget))) return false;
            if (schema.TryGetProperty("uniqueItems", out var unique) && unique.GetBoolean())
                for (var i = 0; i < items.Length; i++) for (var j = 0; j < i; j++)
                { budget.Spend(); if (JsonElement.DeepEquals(items[i], items[j])) return false; }
        }
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()!;
            if (!Range(text.EnumerateRunes().Count(), schema, "minLength", "maxLength")) return false;
            if (schema.TryGetProperty("pattern", out var pattern) && !Regex.IsMatch(text, pattern.GetString()!, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))) return false;
        }
        if (value.ValueKind == JsonValueKind.Number)
        {
            var number = value.GetDecimal();
            if (!Range(number, schema, "minimum", "maximum")) return false;
            if (schema.TryGetProperty("exclusiveMinimum", out var min) && number <= min.GetDecimal()) return false;
            if (schema.TryGetProperty("exclusiveMaximum", out var max) && number >= max.GetDecimal()) return false;
            if (schema.TryGetProperty("multipleOf", out var multiple) && (multiple.GetDecimal() <= 0 || number % multiple.GetDecimal() != 0)) return false;
        }
        return true;
    }
    private static bool Range(decimal value, JsonElement schema, string min, string max) =>
        (!schema.TryGetProperty(min, out var lower) || value >= lower.GetDecimal()) &&
        (!schema.TryGetProperty(max, out var upper) || value <= upper.GetDecimal());
    private static bool IsType(JsonElement value, string? type) => type switch
    {
        "object" => value.ValueKind == JsonValueKind.Object, "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String, "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null, "number" => value.ValueKind == JsonValueKind.Number,
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) && decimal.Truncate(number) == number,
        _ => throw new ArgumentException("Unsupported tool schema type.")
    };
}

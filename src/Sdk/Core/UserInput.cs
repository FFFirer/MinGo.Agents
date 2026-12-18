using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MinGo.Agents.Core;

public sealed record QuestionOption(string Id, string Label, string? Description = null, bool Recommended = false);
public sealed record Question(string Id, string Prompt, string Type, bool Required = true, bool AllowCustom = false,
    QuestionOption[]? Options = null, int? Min = null, int? Max = null);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record QuestionAnswer(string QuestionId, string[]? SelectedOptionIds = null, string? Text = null, bool Skipped = false);
public sealed record UserInput(Question[] Questions)
{
    public const string Name = "request_user_input";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false, NumberHandling = JsonNumberHandling.Strict
    };

    public static AgentTool Tool { get; } = new(new(Name,
        "Ask the user for missing information. Wait for answers before proceeding. Never use for authorization.",
        JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","required":["questions"],"additionalProperties":false,"properties":{
          "questions":{"type":"array","minItems":1,"maxItems":3,"items":{"type":"object",
          "required":["id","prompt","type"],"additionalProperties":false,"properties":{
            "id":{"type":"string"},"prompt":{"type":"string","maxLength":2000},
            "type":{"type":"string","enum":["single","multiple","text"]},
            "required":{"type":"boolean","default":true},"allowCustom":{"type":"boolean"},
            "min":{"type":"integer"},"max":{"type":"integer"},
            "options":{"type":"array","maxItems":6,"items":{"type":"object","required":["id","label"],
              "additionalProperties":false,"properties":{"id":{"type":"string"},"label":{"type":"string"},
              "description":{"type":"string"},"recommended":{"type":"boolean"}}}}
          }}}
        }}
        """)), (_, _) => throw new InvalidOperationException("Requires an interactive agent loop."))
    {
        Semantics = new ToolSemantics
        {
            Kind = ToolKind.AskUser,
            ParseQuestions = Parse,
            AnswerQuestions = (input, answers) => input.Result(answers),
            InvalidArgumentsResult = "Invalid request_user_input questions. Check ids, types, options and selection limits."
        }
    };

    private static bool Blank(string? value) => string.IsNullOrWhiteSpace(value);
    public static UserInput? Parse(string arguments)
    {
        if (Encoding.UTF8.GetByteCount(arguments) > 32768) return null;
        try
        {
            var input = JsonSerializer.Deserialize<UserInput>(arguments, Json);
            if (input?.Questions is not { Length: >= 1 and <= 3 } questions) return null;
            var ids = new HashSet<string>();
            foreach (var q in questions)
            {
                if (q is null || Blank(q.Id) || !ids.Add(q.Id) || Blank(q.Prompt) || q.Prompt.Length > 2000 ||
                    q.Type is not ("text" or "single" or "multiple")) return null;
                var options = q.Options ?? [];
                if (options.Length > 6 || options.Any(o => o is null || Blank(o.Id) || Blank(o.Label)) ||
                    options.DistinctBy(o => o.Id).Count() != options.Length ||
                    (q.Type == "text") != (options.Length == 0) || q.Type == "text" && q.AllowCustom ||
                    q.Type != "multiple" && (q.Min.HasValue || q.Max.HasValue)) return null;
                var limit = options.Length + (q.AllowCustom ? 1 : 0);
                if (q.Type == "multiple" && ((q.Min ?? 1) < 1 || (q.Max ?? limit) > limit ||
                    (q.Min ?? 1) > (q.Max ?? limit))) return null;
            }
            return input;
        }
        catch (JsonException) { return null; }
    }

    public string Result(QuestionAnswer[] answers)
    {
        if (answers.Length != Questions.Length || answers.Any(a => a is null)) throw new ArgumentException();
        var normalized = new List<QuestionAnswer>();
        foreach (var q in Questions)
        {
            var answer = answers.FirstOrDefault(a => a.QuestionId == q.Id) ?? throw new ArgumentException();
            var ids = answer.SelectedOptionIds ?? [];
            var text = answer.Text?.Trim();
            var count = ids.Length + (Blank(text) ? 0 : 1);
            if (ids.Distinct().Count() != ids.Length || ids.Any(id => q.Options?.Any(o => o.Id == id) != true) ||
                text?.Length > 8000 || !Blank(text) && q.Type != "text" && !q.AllowCustom ||
                (answer.Skipped ? q.Required || count != 0 :
                    count < (q.Min ?? 1) || count > (q.Max ?? (q.Type == "multiple" ? 7 : 1))))
                throw new ArgumentException("Invalid answer.");
            normalized.Add(answer with { SelectedOptionIds = ids.Order(StringComparer.Ordinal).ToArray(), Text = text });
        }
        return JsonSerializer.Serialize(new { answers = normalized }, Json);
    }
}

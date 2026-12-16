namespace MinGo.Agents.Core;

public sealed record ContextMessagePreview(int Index, string Role, string Preview, bool Removed);
public sealed record ContextProjection(ContextBudget Before, ContextBudget After, int ToolPreviewCharacters,
    long SystemTokens, long ToolDefinitionTokens, long MessageTokens, IReadOnlyList<ContextMessagePreview> Messages,
    string? SystemPreview = null);

/// <summary>Projects a request without mutating durable conversation or tool evidence.</summary>
public static class ContextProjector
{
    public static (ModelRequest Request, ContextProjection Diagnostics) Project(ModelRequest original,
        ModelContextLimits limits, int currentTurnStart, bool allowHistoryTrimming = true)
    {
        var before = limits.Measure(original);
        var indexed = original.Messages.Select((m, i) => (Message: m, Index: i)).ToList();
        var preview = ToolResultReader.PageSize;
        var canRead = original.Tools.Any(tool => tool.Name == ToolResultReader.Name);
        ModelRequest Build() => original with { Messages = indexed.Select(x => canRead ? ToolResultReader.Project(x.Message, preview) : x.Message).ToArray() };
        var request = Build();
        if (limits.Measure(request).Exceeded)
        {
            preview = 512;
            request = Build();
        }
        while (allowHistoryTrimming && limits.Measure(request).Exceeded)
        {
            // Drop one complete historical user turn, including its tool call/result pairs.
            var first = indexed.FindIndex(x => x.Message.Role == "user" && !x.Message.PreserveInContext);
            if (first < 0 || indexed[first].Index >= currentTurnStart) break;
            var next = indexed.FindIndex(first + 1, x => x.Message.Role == "user");
            if (next < 0 || indexed[next].Index > currentTurnStart) break;
            var from = indexed[first].Index;
            var to = indexed[next].Index;
            indexed.RemoveAll(x => x.Index >= from && x.Index < to && x.Message.Role != "system" && !x.Message.PreserveInContext);
            request = Build();
        }
        var retained = indexed.Select(x => x.Index).ToHashSet();
        var empty = original with { Messages = [], Tools = [] };
        var system = limits.Measure(empty).EstimatedInputTokens;
        var tools = limits.Measure(empty with { Tools = original.Tools }).EstimatedInputTokens - system;
        var after = limits.Measure(request);
        return (request, new(before, after, canRead ? preview : 0, system, tools, after.EstimatedInputTokens - system - tools,
            original.Messages.Select((m, i) => new ContextMessagePreview(i, m.Role,
                m.HideFromContextPreview ? "" : m.Text[..Math.Min(160, m.Text.Length)], !retained.Contains(i))).ToList().AsReadOnly(),
                original.SystemPrompt?[..Math.Min(160, original.SystemPrompt.Length)]));
    }
}

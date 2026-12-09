using System.Text;
using System.Text.Json;

namespace MinGo.Agents.Core;

public sealed record ModelContextLimits(int WindowTokens, int ReservedOutputTokens)
{
    public static ModelContextLimits Default { get; } = new(32_768, 4_096);

    internal ContextBudget Measure(ModelRequest request)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(WindowTokens);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ReservedOutputTokens);
        if (ReservedOutputTokens >= WindowTokens)
            throw new ArgumentException("The output reserve must be smaller than the context window.");

        long tokens = 16 + Estimate(request.SystemPrompt);
        foreach (var message in request.Messages)
        {
            tokens += 8 + Estimate(message.Role) + Estimate(message.Text);
            foreach (var attachment in message.Attachments)
                tokens += attachment.MediaType == "text/plain"
                    ? Estimate(Encoding.UTF8.GetString(Convert.FromBase64String(attachment.Data)))
                    : 1024L + (attachment.Data.Length * 3L / 4 / 1024) * 256;
            foreach (var call in message.ToolCalls)
                tokens += 8 + Estimate(call.Id) + Estimate(call.Name) +
                    Estimate(message.Role == "tool" ? null : call.Arguments) + Estimate(call.ThoughtSignature);
        }
        foreach (var tool in request.Tools)
            tokens += 16 + Estimate(tool.Name) + Estimate(tool.Description) + Estimate(tool.Parameters.GetRawText());
        return new(tokens, WindowTokens, ReservedOutputTokens);
    }

    private static long Estimate(string? value) =>
        value is null ? 0 : (Encoding.UTF8.GetByteCount(value) + 2L) / 3;
}

public sealed record ContextBudget(long EstimatedInputTokens, int WindowTokens, int ReservedOutputTokens)
{
    public bool Exceeded => EstimatedInputTokens > WindowTokens - ReservedOutputTokens;
}

internal static class ToolProgress
{
    internal static bool RepeatedRound(IReadOnlyList<AgentMessage> context, int start)
    {
        var latest = FindRound(context.Count);
        if (latest < start) return false;
        var previous = FindRound(latest);
        if (previous < start || latest - previous != context.Count - latest) return false;

        for (var offset = 1; offset < latest - previous; offset++)
        {
            var left = context[previous + offset];
            var right = context[latest + offset];
            if (left.Text != right.Text || left.ToolError != right.ToolError ||
                left.Call is not { } oldCall || right.Call is not { } newCall ||
                oldCall.Name != newCall.Name || !SameArguments(oldCall.Arguments, newCall.Arguments))
                return false;
        }
        return true;

        int FindRound(int end)
        {
            var index = end - 1;
            while (index >= start && context[index].Role == "tool") index--;
            return index >= start && context[index].Role == "assistant" && end - index > 1 &&
                context[index].ToolCalls.Count == end - index - 1 ? index : -1;
        }
    }

    private static bool SameArguments(string left, string right)
    {
        if (left == right) return true;
        try
        {
            using var first = JsonDocument.Parse(left);
            using var second = JsonDocument.Parse(right);
            return JsonElement.DeepEquals(first.RootElement, second.RootElement);
        }
        catch (JsonException) { return false; }
    }
}

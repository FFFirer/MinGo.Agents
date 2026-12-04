using System.Diagnostics;
using System.Text;
using MinGo.Agents.Core;

namespace MinGo.Agents.Providers;

internal static class ModelCompletion
{
    public static IReadOnlyList<AgentMessage> WithSystemPrompt(ModelRequest request) =>
        request.SystemPrompt is { } prompt ? [new("system", prompt), .. request.Messages] : request.Messages;

    public static async Task<AgentMessage> CollectAsync(IAsyncEnumerable<ModelUpdate> updates,
        Func<string, ValueTask>? onDelta, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var text = new StringBuilder();
        var calls = new List<ToolCall>();
        ModelUsage? usage = null;
        string? responseModel = null;
        string? upstreamId = null;
        string? finishReason = null;
        double? firstOutput = null;
        await foreach (var update in updates.WithCancellation(ct))
        {
            if (update.Usage is { } current)
                usage = usage is null ? current : current.Merge(usage);
            responseModel = update.ResponseModel ?? responseModel;
            upstreamId = update.UpstreamId ?? upstreamId;
            finishReason = update.FinishReason ?? finishReason;
            if (update.Tool is { } call)
            {
                firstOutput ??= Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                calls.Add(call);
            }
            if (update.Text is { Length: > 0 } delta)
            {
                firstOutput ??= Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                text.Append(delta);
                if (onDelta is not null) await onDelta(delta);
            }
        }
        ct.ThrowIfCancellationRequested();
        return new AgentMessage("assistant", text.ToString(), calls.FirstOrDefault())
        {
            Calls = calls.Count > 0 ? calls.ToArray() : null,
            ModelResponse = new(usage, responseModel, upstreamId, finishReason, firstOutput)
        };
    }
}

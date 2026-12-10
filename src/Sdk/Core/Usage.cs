using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace MinGo.Agents.Core;

public sealed record ModelUsage(long? Input, long? Output, long? CacheRead = null,
    long? CacheWrite = null, long? Reasoning = null)
{
    public ModelUsage Merge(ModelUsage previous) => new(Input ?? previous.Input, Output ?? previous.Output,
        CacheRead ?? previous.CacheRead, CacheWrite ?? previous.CacheWrite, Reasoning ?? previous.Reasoning);

}

public sealed record ModelCost(decimal Amount, string Currency, string PriceVersion);

public sealed record ModelCall(Guid Id, int Round, string Provider, string RequestedModel, DateTimeOffset StartedAt)
{
    public Guid? LogicalCallId { get; init; }
    public int Attempt { get; init; } = 1;
    public double? DurationMs { get; init; }
    public string Purpose { get; init; } = "inference";
    public ContextBudget? ContextBudget { get; init; }
    public ContextProjection? ContextProjection { get; init; }
    public bool RepeatedToolRound { get; init; }
    public string? StageId { get; init; }
    public string? ResponseModel { get; init; }
    public string? UpstreamId { get; init; }
    public string? FinishReason { get; init; }
    public string Status { get; init; } = "running";
    public DateTimeOffset? EndedAt { get; init; }
    public double? FirstOutputMs { get; init; }
    public ModelUsage? Usage { get; init; }
    public ModelCost? Cost { get; init; }
    public string? SpanId { get; init; }
    public IReadOnlyList<string> ReplayedToolIds { get; init; } = [];
}

public static class AgentDiagnostics
{
    public const string SourceName = "MinGo.Agents";
    public static ActivitySource Source { get; } = new(SourceName);
    private static readonly Meter Meter = new(SourceName);
    private static readonly Histogram<double> ModelDuration = Meter.CreateHistogram<double>("gen_ai.client.operation.duration", "s");
    private static readonly Histogram<long> Tokens = Meter.CreateHistogram<long>("gen_ai.client.token.usage", "{token}");
    private static readonly Counter<long> ToolCount = Meter.CreateCounter<long>("mingo.tool.executions");
    private static readonly Histogram<double> ToolDuration = Meter.CreateHistogram<double>("mingo.tool.duration", "s");

    internal static void Record(ModelCall call)
    {
        if (call.EndedAt is { } end)
            ModelDuration.Record((end - call.StartedAt).TotalSeconds);
        if (call.Usage?.Input is { } input)
            Tokens.Record(input, new KeyValuePair<string, object?>("gen_ai.token.type", "input"));
        if (call.Usage?.Output is { } output)
            Tokens.Record(output, new KeyValuePair<string, object?>("gen_ai.token.type", "output"));
    }

    internal static void Record(ToolExecution tool)
    {
        var status = new KeyValuePair<string, object?>("mingo.status", tool.Status);
        ToolCount.Add(1, status);
        if (tool.StartedAt is { } start && tool.EndedAt is { } end)
            ToolDuration.Record((end - start).TotalSeconds, status);
    }
}

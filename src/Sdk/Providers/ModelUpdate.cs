using MinGo.Agents.Core;

namespace MinGo.Agents.Providers;

public sealed record ModelUpdate(string? Text = null, ToolCall? Tool = null)
{
    public ModelUsage? Usage { get; init; }
    public string? ResponseModel { get; init; }
    public string? UpstreamId { get; init; }
    public string? FinishReason { get; init; }
}

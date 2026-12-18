namespace MinGo.Agents.Core;

/// <summary>Declares which optional request features a provider supports. Unsupported features degrade explicitly before dispatch.</summary>
public sealed record ModelProviderCapabilities
{
    public static ModelProviderCapabilities Default { get; } = new();

    /// <summary>Provider accepts <see cref="ModelRequest.ReasoningEffort"/>; when false the field is dropped instead of sent.</summary>
    public bool SupportsReasoningEffort { get; init; } = true;

    /// <summary>Provider accepts replaying private <see cref="ToolCall.ThoughtSignature"/> values; when false signatures are dropped before sending.</summary>
    public bool SupportsThoughtSignatureReplay { get; init; } = true;

    /// <summary>Applies explicit degradation for optional request features this provider does not declare support for.</summary>
    public ModelRequest Adapt(ModelRequest request)
    {
        if (!SupportsReasoningEffort && request.ReasoningEffort is not null)
            request = request with { ReasoningEffort = null };
        if (!SupportsThoughtSignatureReplay && HasThoughtSignature(request))
            request = request with { Messages = request.Messages.Select(WithoutThoughtSignature).ToArray() };
        return request;
    }

    private static bool HasThoughtSignature(ModelRequest request) =>
        request.Messages.Any(message => message.Call?.ThoughtSignature is not null ||
            message.Calls?.Any(call => call.ThoughtSignature is not null) == true);

    private static AgentMessage WithoutThoughtSignature(AgentMessage message)
    {
        if (message.Call?.ThoughtSignature is null && message.Calls?.Any(call => call.ThoughtSignature is not null) != true)
            return message;
        return message with
        {
            Call = message.Call is { ThoughtSignature: not null } single ? single with { ThoughtSignature = null } : message.Call,
            Calls = message.Calls?.Select(call => call.ThoughtSignature is null ? call : call with { ThoughtSignature = null }).ToArray()
        };
    }
}

/// <summary>Unified response metadata observation: metadata-bearing updates are delivered only when the merged snapshot changes.</summary>
public sealed class ModelResponseObservation(Func<ModelResponseMetadata, CancellationToken, ValueTask>? observe)
{
    private ModelResponseMetadata? last;

    public async ValueTask DeliverAsync(ModelResponseMetadata metadata, bool metadataBearing, CancellationToken ct)
    {
        if (observe is null || !metadataBearing || metadata == last) return;
        await observe(metadata, ct);
        last = metadata;
    }
}

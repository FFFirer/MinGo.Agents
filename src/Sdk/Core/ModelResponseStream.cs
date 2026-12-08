using System.Threading.Channels;

namespace MinGo.Agents.Core;

/// <summary>Owns backpressure and cancellation when adapting a model callback into a consumer stream.</summary>
internal sealed class ModelResponseStream : IAsyncDisposable
{
    private readonly Channel<string> deltas = Channel.CreateBounded<string>(new BoundedChannelOptions(16)
    {
        SingleReader = true,
        SingleWriter = true
    });
    private readonly CancellationTokenSource stop;
    public Task<AgentMessage> Completion { get; }

    public ModelResponseStream(IModelProvider provider, ModelRequest request, CancellationToken ct)
    {
        stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Completion = CompleteAsync(provider, request);
    }

    private async Task<AgentMessage> CompleteAsync(IModelProvider provider, ModelRequest request)
    {
        try { return await provider.CompleteAsync(request, delta => deltas.Writer.WriteAsync(delta, stop.Token), stop.Token); }
        finally { deltas.Writer.TryComplete(); }
    }

    public IAsyncEnumerable<string> ReadAsync(CancellationToken ct) => deltas.Reader.ReadAllAsync(ct);

    public async ValueTask DisposeAsync()
    {
        if (!Completion.IsCompleted) stop.Cancel();
        try { await Completion; }
        catch (Exception) { /* Completion is observed by the reader; cleanup must preserve its original failure. */ }
        finally { stop.Dispose(); }
    }
}

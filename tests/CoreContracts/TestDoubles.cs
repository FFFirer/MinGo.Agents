using MinGo.Agents.Core;

sealed class ScriptedProvider(AgentMessage[] replies) : IModelProvider
{
    public ModelContextLimits? ContextLimits { get; init; }
    private int next;
    public ModelRequest? Last { get; private set; }

    public async Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta,
        CancellationToken cancellationToken)
    {
        Last = request;
        if (next == replies.Length) throw new InvalidOperationException("Provider failure");
        var reply = replies[next++];
        if (onDelta is not null && reply.Text.Length > 0) await onDelta(reply.Text);
        return reply;
    }
}

sealed class BlockingProvider : IModelProvider
{
    private int calls;
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource SecondEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta,
        CancellationToken cancellationToken)
    {
        var signal = Interlocked.Increment(ref calls) == 1 ? Entered : SecondEntered;
        signal.TrySetResult();
        await Release.Task.WaitAsync(cancellationToken);
        if (onDelta is not null) await onDelta("done");
        return new("assistant", "done");
    }
}

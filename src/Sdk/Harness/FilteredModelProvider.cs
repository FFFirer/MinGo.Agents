using System.Text;
using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

// The protected outer wrapper also covers middleware short circuits and the final returned message.
internal sealed class FilteredModelProvider(IModelProvider provider, ITextFilter[] filters) : IPreparedModelProvider
{
    public ModelContextLimits? ContextLimits => provider.ContextLimits;
    public IReadOnlyList<string> InputModalities => provider.InputModalities;
    public ModelProviderCapabilities Capabilities => provider.Capabilities;
    public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta, CancellationToken ct) =>
        CompletePreparedAsync(request, onDelta, input => input, ct);

    public async Task<AgentMessage> CompletePreparedAsync(ModelRequest request, Func<string, ValueTask>? onDelta,
        Func<ModelRequest, ModelRequest> prepare, CancellationToken ct)
    {
        var sessions = new List<ITextFilterSession>();
        var raw = new StringBuilder();
        var visible = new StringBuilder();
        using var gate = new SemaphoreSlim(1);
        try
        {
            foreach (var filter in filters)
            {
                try { sessions.Add(filter.CreateSession() ?? throw new HarnessPolicyException("empty_filter_session")); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { throw new HarnessPolicyException("text_filter"); }
            }
            var message = provider is IPreparedModelProvider prepared
                ? await prepared.CompletePreparedAsync(request, Receive, prepare, ct)
                : await provider.CompleteAsync(prepare(request), Receive, ct);
            if (message.ModelResponse is { } metadata && request.ObserveResponse is { } observe)
                await observe(metadata, ct);
            await gate.WaitAsync(ct);
            try
            {
                if (raw.Length > 0 && message.Text != raw.ToString()) throw new HarnessPolicyException("text_filter");
                var tail = await ApplyAsync(raw.Length == 0 ? message.Text : "", true);
                visible.Append(tail);
                if (onDelta is not null && tail.Length > 0) await onDelta(tail);
                return message with { Text = visible.ToString() };
            }
            finally { gate.Release(); }
        }
        finally
        {
            Exception? failure = null;
            foreach (var session in sessions.AsEnumerable().Reverse().Distinct<ITextFilterSession>(ReferenceEqualityComparer.Instance))
            {
                try { await session.DisposeAsync(); }
                catch (Exception) { failure = new HarnessPolicyException("text_filter_disposal"); }
            }
            if (failure is not null) throw failure;
        }

        async ValueTask<string> ApplyAsync(string delta, bool final)
        {
            try
            {
                foreach (var session in sessions) delta = await session.PushAsync(delta, final, ct)
                    ?? throw new HarnessPolicyException("empty_filtered_text");
                return delta;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { throw new HarnessPolicyException("text_filter"); }
        }
        async ValueTask Receive(string delta)
        {
            await gate.WaitAsync(ct);
            try
            {
                raw.Append(delta);
                var output = await ApplyAsync(delta, false);
                visible.Append(output);
                if (onDelta is not null && output.Length > 0) await onDelta(output);
            }
            finally { gate.Release(); }
        }
    }
}

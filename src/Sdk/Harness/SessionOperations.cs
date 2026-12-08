using System.Collections.Concurrent;
using System.Threading.Channels;

namespace MinGo.Agents.Harness;

/// <summary>Process-local session exclusion and steering. Storage revisions protect durable commits.</summary>
internal sealed class SessionOperations
{
    private readonly ConcurrentDictionary<Guid, bool> active = new();
    private readonly ConcurrentDictionary<(Guid Session, Guid Run), SteeringInbox> steering = new();

    public bool IsRunning(Guid id) => active.TryGetValue(id, out var running) && running;
    public IDisposable Enter(Guid id, bool running = false)
    {
        if (!active.TryAdd(id, running)) throw new SessionBusyException();
        return new Lease(() => active.TryRemove(id, out _));
    }
    public bool TrySteer(Guid session, Guid run, string text) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= 32000 &&
        steering.TryGetValue((session, run), out var inbox) && inbox.TryAdd(text.Trim());
    public void Attach(Guid session, Guid run, SteeringInbox inbox) => steering.TryAdd((session, run), inbox);
    public void Detach(Guid session, Guid run) => steering.TryRemove((session, run), out _);

    internal sealed class SteeringInbox
    {
        private readonly Channel<string> pending = Channel.CreateBounded<string>(1);
        public bool TryAdd(string text) => pending.Writer.TryWrite(text);
        public string? Take() => pending.Reader.TryRead(out var text) ? text : null;
        public void Close() => pending.Writer.TryComplete();
    }

    private sealed class Lease(Action release) : IDisposable
    {
        private Action? action = release;
        public void Dispose() => Interlocked.Exchange(ref action, null)?.Invoke();
    }
}

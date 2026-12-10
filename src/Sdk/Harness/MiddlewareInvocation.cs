using System.Runtime.CompilerServices;

namespace MinGo.Agents.Harness;

internal static class MiddlewareInvocation
{
    internal static async Task<TResult> CallAsync<TInput, TResult>(TInput input, CancellationToken ct,
        Func<TInput, Func<TInput, CancellationToken, Task<TResult>>, CancellationToken, Task<TResult>> invoke,
        Func<TInput, CancellationToken, Task<TResult>> next)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var gate = new object();
        var active = true;
        var called = false;
        Task<TResult>? pending = null;
        Task<TResult> Guarded(TInput value, CancellationToken token)
        {
            lock (gate)
            {
                if (!active || called) throw new InvalidOperationException("next is valid once during its middleware invocation.");
                called = true;
                return pending = ForwardAsync(value, token);
            }
        }
        async Task<TResult> ForwardAsync(TInput value, CancellationToken token)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token);
            linked.Token.ThrowIfCancellationRequested();
            return await next(value, linked.Token);
        }
        try { return await invoke(input, Guarded, lifetime.Token); }
        finally
        {
            Task<TResult>? outstanding;
            lock (gate) { active = false; outstanding = pending; }
            try { if (outstanding is { IsCompleted: false }) await lifetime.CancelAsync(); }
            // Drain even when middleware or a cancellation callback throws.
            finally { if (outstanding is not null) await outstanding; }
        }
    }

    internal static async IAsyncEnumerable<T> Stream<T>(
        Func<Func<CancellationToken, IAsyncEnumerable<T>>, CancellationToken, IAsyncEnumerable<T>> invoke,
        Func<CancellationToken, IAsyncEnumerable<T>> next,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var invocation = new StreamInvocation<T>(next, ct);
        await foreach (var item in invoke(invocation.Next, invocation.Token).WithCancellation(invocation.Token))
            yield return item;
    }

    private sealed class StreamInvocation<T>(Func<CancellationToken, IAsyncEnumerable<T>> next, CancellationToken ct) : IAsyncDisposable
    {
        private readonly object gate = new();
        private readonly CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        private bool active = true;
        private bool called;
        private bool enumerated;
        private bool moving;
        private bool nextClosed;
        private Task? closing;
        private IAsyncEnumerator<T>? inner;
        private Task<bool>? pending;
        private CancellationTokenSource? enumeration;
        internal CancellationToken Token => lifetime.Token;

        internal IAsyncEnumerable<T> Next(CancellationToken token)
        {
            lock (gate)
            {
                CheckActive();
                if (called) throw new InvalidOperationException("next can only be called once.");
                called = true;
                return new GuardedEnumerable(this, token);
            }
        }

        private void CheckActive()
        {
            if (!active) throw new InvalidOperationException("The middleware invocation has ended.");
        }

        private IAsyncEnumerator<T> Enumerate(CancellationToken supplied, CancellationToken consumer)
        {
            lock (gate)
            {
                CheckActive();
                if (nextClosed) throw new InvalidOperationException("The next stream has been closed.");
                if (enumerated) throw new InvalidOperationException("next can only be enumerated once.");
                enumerated = true;
                enumeration = CancellationTokenSource.CreateLinkedTokenSource(Token, supplied, consumer);
                enumeration.Token.ThrowIfCancellationRequested();
                inner = next(enumeration.Token).GetAsyncEnumerator(enumeration.Token);
                return new GuardedEnumerator(this);
            }
        }

        private ValueTask<bool> MoveNextAsync()
        {
            lock (gate)
            {
                CheckActive();
                if (nextClosed) throw new InvalidOperationException("The next stream has been closed.");
                if (moving) throw new InvalidOperationException("Concurrent MoveNextAsync calls are not supported.");
                moving = true;
                return new(pending = MoveAsync());
            }
        }

        private async Task<bool> MoveAsync()
        {
            try
            {
                Token.ThrowIfCancellationRequested();
                return await inner!.MoveNextAsync();
            }
            finally { lock (gate) moving = false; }
        }

        public async ValueTask DisposeAsync()
        {
            lock (gate)
            {
                if (!active) return;
                active = false;
            }
            try
            {
                try { await lifetime.CancelAsync(); }
                finally { await CloseNextAsync(); }
            }
            finally { lifetime.Dispose(); }
        }

        private ValueTask CloseNextAsync()
        {
            lock (gate)
            {
                nextClosed = true;
                return new(closing ??= CloseAsync());
            }
        }

        private async Task CloseAsync()
        {
            try
            {
                try { if (enumeration is not null) await enumeration.CancelAsync(); }
                finally { if (pending is not null) await pending; }
            }
            finally
            {
                try { if (inner is not null) await inner.DisposeAsync(); }
                finally { enumeration?.Dispose(); }
            }
        }

        private sealed class GuardedEnumerable(StreamInvocation<T> owner, CancellationToken token) : IAsyncEnumerable<T>
        {
            public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken ct = default) => owner.Enumerate(token, ct);
        }
        private sealed class GuardedEnumerator(StreamInvocation<T> owner) : IAsyncEnumerator<T>
        {
            public T Current => owner.inner!.Current;
            public ValueTask<bool> MoveNextAsync() => owner.MoveNextAsync();
            public ValueTask DisposeAsync() => owner.CloseNextAsync();
        }
    }
}

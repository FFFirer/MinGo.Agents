using System.Runtime.CompilerServices;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;

internal sealed class TurnExecutions(IHostApplicationLifetime lifetime, ILogger<TurnExecutions> logger)
{
    private readonly object gate = new();
    private readonly Dictionary<(Guid Session, Guid Execution), Execution> executions = [];
    private readonly Dictionary<Guid, Execution> active = [];

    public bool Start(Guid sessionId, Guid executionId, string? prompt,
        Func<CancellationToken, IAsyncEnumerable<AgentEvent>> execute)
    {
        lock (gate)
        {
            var cutoff = DateTimeOffset.UtcNow.AddMinutes(-10);
            foreach (var key in executions.Where(item => item.Value.EndedAt < cutoff).Select(item => item.Key).ToArray())
                executions.Remove(key);

            var keyForExecution = (sessionId, executionId);
            if (executions.ContainsKey(keyForExecution)) return true;
            if (active.ContainsKey(sessionId)) return false;

            var execution = new Execution(executionId, prompt, lifetime.ApplicationStopping);
            executions.Add(keyForExecution, execution);
            active.Add(sessionId, execution);
            _ = Task.Run(() => RunAsync(sessionId, execution, execute));
            return true;
        }
    }

    public object? Current(Guid sessionId)
    {
        lock (gate)
            return active.TryGetValue(sessionId, out var execution)
                ? new { execution.Id, execution.Prompt }
                : null;
    }

    public Execution? Find(Guid sessionId, Guid executionId)
    {
        lock (gate)
            return executions.GetValueOrDefault((sessionId, executionId));
    }

    public bool TrySteer(Guid sessionId, Guid executionId, Guid runId, string text, AgentRuntime agent)
    {
        lock (gate)
            return active.TryGetValue(sessionId, out var execution) && execution.Id == executionId &&
                !execution.Token.IsCancellationRequested && agent.TrySteer(sessionId, runId, text);
    }

    public bool Stop(Guid sessionId, Guid executionId)
    {
        lock (gate)
        {
            if (!executions.TryGetValue((sessionId, executionId), out var execution)) return false;
            if (execution.EndedAt is null) execution.Stop();
            return true;
        }
    }

    private async Task RunAsync(Guid sessionId, Execution execution,
        Func<CancellationToken, IAsyncEnumerable<AgentEvent>> execute)
    {
        var terminal = new AgentEvent("done");
        try
        {
            await foreach (var update in execute(execution.Token))
            {
                if (update.Type is "done" or "approval_required" or "run_paused" or "context_limit")
                    terminal = update;
                else
                    execution.Publish(update);
            }
        }
        catch (Exception exception)
        {
            terminal = exception switch
            {
                OperationCanceledException when execution.Stopped => new("stopped"),
                OperationCanceledException when execution.Token.IsCancellationRequested => new("error", "生成超时或服务正在关闭。"),
                SessionBusyException => new("error", "此会话正在处理另一项操作。"),
                KeyNotFoundException => new("error", "会话或运行记录不存在。"),
                ApprovalConflictException => new("error", "运行状态已变更或待执行工具已不可用，请刷新会话。"),
                TurnCapacityException { Code: "provider_capacity" } => new("error", "此模型提供商正在处理较多请求，请稍后重试。"),
                TurnCapacityException => new("error", "服务正在处理较多请求，请稍后重试。"),
                _ => new("error", "生成失败，请检查模型配置后重试。")
            };
            logger.LogDebug("Execution ended for session {SessionId} ({ErrorType})", sessionId, exception.GetType().Name);
        }

        lock (gate)
        {
            active.Remove(sessionId);
            execution.EndedAt = DateTimeOffset.UtcNow;
            execution.Publish(terminal, terminal: true);
        }

        await execution.DisposeAsync();
    }

    internal sealed class Execution
    {
        private readonly object gate = new();
        private readonly List<AgentEvent> events = [];
        private readonly CancellationTokenSource cancellation;
        private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? stopping;
        private bool finished;
        private volatile bool stopped;

        public Execution(Guid id, string? prompt, CancellationToken shutdown)
        {
            Id = id;
            Prompt = prompt;
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            cancellation.CancelAfter(TimeSpan.FromMinutes(3));
        }

        public Guid Id { get; }
        public string? Prompt { get; }
        public DateTimeOffset? EndedAt { get; set; }
        public CancellationToken Token => cancellation.Token;
        public bool Stopped => stopped;

        public void Stop()
        {
            stopped = true;
            stopping ??= cancellation.CancelAsync();
        }

        public async Task DisposeAsync()
        {
            try
            {
                if (stopping is not null) await stopping;
            }
            finally { cancellation.Dispose(); }
        }

        public void Publish(AgentEvent update, bool terminal = false)
        {
            lock (gate)
            {
                events.Add(update);
                finished = terminal;
                changed.TrySetResult();
                changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public async IAsyncEnumerable<AgentEvent> ReadAsync(int offset, [EnumeratorCancellation] CancellationToken disconnected)
        {
            var index = Math.Max(0, offset);
            while (true)
            {
                AgentEvent[] batch;
                Task next;
                bool complete;
                lock (gate)
                {
                    index = Math.Min(index, finished ? events.Count - 1 : events.Count);
                    batch = [.. events.GetRange(index, Math.Min(128, events.Count - index))];
                    index += batch.Length;
                    next = changed.Task;
                    complete = finished && index == events.Count;
                }
                foreach (var update in batch)
                {
                    disconnected.ThrowIfCancellationRequested();
                    yield return update;
                }
                if (complete) yield break;
                if (batch.Length == 0) await next.WaitAsync(disconnected);
            }
        }
    }
}

using System.Runtime.CompilerServices;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;

namespace MinGo.Agents.Hosting;

public sealed class RunHost(AgentRuntime agent, CancellationToken shutdown = default,
    int eventCapacity = 2048, Action<Guid, string>? reportError = null, TimeProvider? timeProvider = null)
{
    private readonly object gate = new();
    private readonly Dictionary<(Guid Session, Guid Execution), Execution> executions = [];
    private readonly Dictionary<Guid, Execution> active = [];

    private readonly int capacity = eventCapacity > 0 ? eventCapacity : throw new ArgumentOutOfRangeException(nameof(eventCapacity));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public AgentToolDefinition[] ListTools() => agent.ListTools();
    public Task<SessionContextSnapshot?> GetContextAsync(Guid id, CancellationToken ct = default) => agent.GetContextAsync(id, ct);
    public Task<AgentSession?> CompressContextAsync(Guid id, CancellationToken ct = default)
    {
        lock (gate)
        {
            if (active.ContainsKey(id)) throw new SessionBusyException();
            return agent.CompressContextAsync(id, ct);
        }
    }
    public AgentModel[] Models => agent.Models;
    public HarnessDefinition[] ListHarnesses() => agent.ListHarnesses();
    public string? DefaultHarnessId => agent.DefaultHarnessId ?? (agent.ListHarnesses().Any(plan => plan.Id == "general") ? "general" : agent.ListHarnesses().FirstOrDefault()?.Id);
    public Task<AgentSession[]> ListAsync(CancellationToken ct = default) => agent.ListAsync(ct);
    public Task<AgentSession?> GetAsync(Guid id, CancellationToken ct = default) => agent.GetAsync(id, ct);
    public IReadOnlyList<SkillDescriptor> ListSkills(AgentSession session) => agent.ListSkills(session);
    public Task<RunRecoveryInfo?> GetRecoveryAsync(Guid sessionId, Guid runId, CancellationToken ct = default) =>
        agent.GetRecoveryAsync(sessionId, runId, ct);
    public Task<AgentSession> ReconcileAsync(Guid sessionId, Guid runId, ReconciliationDecision decision, CancellationToken ct = default)
    {
        lock (gate)
        {
            if (active.ContainsKey(sessionId)) throw new SessionBusyException();
            return agent.ReconcileAsync(sessionId, runId, decision, ct);
        }
    }
    public Task<AgentSession> CreateAsync(string model, string? title, string harness,
        Guid? workspace = null, string? reasoning = null, CancellationToken ct = default) =>
        agent.CreateAsync(model, title, harness, workspace, reasoning, ct);
    public Task<AgentSession?> RenameAsync(Guid id, string title, CancellationToken ct = default) =>
        agent.RenameAsync(id, title, ct);
    public Task<bool> DeleteAsync(Guid id, CancellationToken ct = default) => agent.DeleteAsync(id, ct);
    public Task<AgentSession?> ConfigureWorkspaceAsync(Guid id, Guid? workspaceId, long expectedRevision, CancellationToken ct = default)
    {
        lock (gate)
        {
            if (active.ContainsKey(id)) throw new SessionBusyException();
            return agent.ConfigureWorkspaceAsync(id, workspaceId, expectedRevision, ct);
        }
    }
    public Task<AgentSession?> ConfigureModelAsync(Guid id, string modelId, string? reasoningEffort, string? protocol,
        long expectedRevision, CancellationToken ct = default)
    {
        lock (gate)
        {
            if (active.ContainsKey(id)) throw new SessionBusyException();
            return agent.ConfigureModelAsync(id, modelId, reasoningEffort, protocol, expectedRevision, ct);
        }
    }
    public Task<AgentSession?> ConfigureAutoContextAsync(Guid id, bool enabled, CancellationToken ct = default)
    {
        lock (gate)
        {
            if (active.ContainsKey(id)) throw new SessionBusyException();
            return agent.ConfigureAutoContextAsync(id, enabled, ct);
        }
    }
    public Task<AgentSession?> ConfigureContextWindowAsync(Guid id, int windowTokens, CancellationToken ct = default)
    {
        lock (gate)
        {
            if (active.ContainsKey(id)) throw new SessionBusyException();
            return agent.ConfigureContextWindowAsync(id, windowTokens, ct);
        }
    }
    public Task<AgentSession?> ConfigureContextAsync(Guid id, ModelContextLimits? limits, CancellationToken ct = default)
    {
        lock (gate)
        {
            if (active.ContainsKey(id)) throw new SessionBusyException();
            return agent.ConfigureContextAsync(id, limits, ct);
        }
    }
    public Task<AgentSession?> ConfigureModelAsync(Guid id, string modelId, string? reasoningEffort, CancellationToken ct = default)
        => ConfigureModelAsync(id, modelId, reasoningEffort, null, ct);

    public Task<AgentSession?> ConfigureModelAsync(Guid id, string modelId, string? reasoningEffort, string? protocol, CancellationToken ct = default)
    {
        lock (gate)
        {
            if (active.ContainsKey(id)) throw new SessionBusyException();
            return agent.ConfigureModelAsync(id, modelId, reasoningEffort, protocol, ct);
        }
    }
    public bool IsRunning(Guid id)
    {
        lock (gate) return active.ContainsKey(id) || agent.IsRunning(id);
    }

    public Task ValidateAttachmentsAsync(Guid id, IReadOnlyList<AgentAttachment> attachments, CancellationToken ct) => agent.ValidateAttachmentsAsync(id, attachments, ct);
    public bool Submit(Guid sessionId, Guid executionId, string prompt, string? taskId = null, IReadOnlyList<AgentAttachment>? attachments = null) =>
        SubmitTurn(new(sessionId, null, prompt) { Attachments = attachments?.ToArray() ?? [], TaskId = taskId, TurnExecutionId = executionId });

    public bool Submit(Guid sessionId, Guid executionId, string prompt, string? taskId,
        IReadOnlyList<AgentAttachment>? attachments, long expectedRevision) =>
        Submit(executionId, new RunTurnInput(sessionId, prompt, expectedRevision) { Attachments = attachments ?? [], TaskId = taskId });

    public bool Submit(Guid executionId, RunTurnInput input) =>
        SubmitTurn(new(input.SessionId, null, input.Prompt) { Attachments = input.Attachments.ToArray(), TaskId = input.TaskId,
            Skill = input.Skill, ExpectedSessionRevision = input.ExpectedRevision, TurnExecutionId = executionId });

    private bool SubmitTurn(HarnessRunRequest request) =>
        Start(request.SessionId, request.TurnExecutionId!.Value, request.Prompt!.Trim(), ct => agent.RunTurnAsync(request, ct));

    public bool Decide(Guid sessionId, Guid executionId, Guid runId, ApprovalDecision decision) =>
        Start(sessionId, executionId, null, ct => agent.DecideAsync(sessionId, runId, decision, ct));

    public bool Resume(Guid sessionId, Guid executionId, Guid runId, int revision) =>
        Start(sessionId, executionId, null, ct => agent.ContinueAsync(sessionId, runId, revision, ct));

    internal bool Invoke(Guid sessionId, Guid invocationId, string? prompt, Guid? runId, int? revision, string? taskId = null) =>
        Start(sessionId, invocationId, prompt, ct => agent.InvokeAsync(sessionId, invocationId, prompt, runId, revision, ct, taskId));

    private void Prune()
    {
        var cutoff = clock.GetUtcNow().AddMinutes(-10);
        foreach (var key in executions.Where(item => item.Value.EndedAt < cutoff).Select(item => item.Key).ToArray())
            executions.Remove(key);
    }

    private bool Start(Guid sessionId, Guid executionId, string? prompt,
        Func<CancellationToken, IAsyncEnumerable<AgentEvent>> execute)
    {
        lock (gate)
        {
            Prune();

            var keyForExecution = (sessionId, executionId);
            if (executions.ContainsKey(keyForExecution)) return true;
            if (shutdown.IsCancellationRequested || active.ContainsKey(sessionId)) return false;

            var execution = new Execution(executionId, prompt, shutdown, capacity);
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

    public bool TrySteer(Guid sessionId, Guid executionId, Guid runId, string text)
    {
        lock (gate)
            return active.TryGetValue(sessionId, out var execution) && execution.Id == executionId &&
                !execution.Token.IsCancellationRequested && agent.TrySteer(sessionId, runId, text);
    }

    public bool Stop(Guid sessionId, Guid executionId)
    {
        lock (gate)
        {
            Prune();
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
                if (update.Type is "done" or "interaction_required" or "approval_required" or "run_paused" or "context_limit" or "reconciliation_required")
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
                ReconciliationConflictException => new("error", "此运行需要先核对未知工具结果，请刷新会话。"),
                SessionRevisionConflictException => new("error", "会话配置已变化，请刷新后重新提交。"),
                SkillAccessException { Code: "skill_capability_missing" } => new("error", "当前会话缺少技能所需的工作区或工具，请调整配置后重试。"),
                SkillAccessException => new("error", "所选技能不可用、权限或版本已变化，请刷新后重新选择。"),
                DuplicateTurnException => new("error", "该请求已受理，请刷新会话查看运行记录。"),
                TurnCapacityException { Code: "provider_capacity" } => new("error", "此模型提供商正在处理较多请求，请稍后重试。") { Code = "provider_capacity" },
                TurnCapacityException => new("error", "服务正在处理较多请求，请稍后重试。") { Code = "global_capacity" },
                _ => new("error", "生成失败，请检查模型配置后重试。")
            };
            try { reportError?.Invoke(sessionId, exception.GetType().Name); } catch { /* Diagnostics must not interrupt completion. */ }
        }

        lock (gate)
        {
            active.Remove(sessionId);
            execution.EndedAt = clock.GetUtcNow();
            execution.Publish(terminal, terminal: true);
        }

        await execution.DisposeAsync();
    }

    public sealed class Execution
    {
        private readonly object gate = new();
        private readonly List<AgentEvent> events = [];
        private readonly CancellationTokenSource cancellation;
        private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? stopping;
        private AgentEvent? terminalEvent;
        private int firstOffset;
        private readonly int capacity;
        private volatile bool stopped;

        internal Execution(Guid id, string? prompt, CancellationToken shutdown, int capacity)
        {
            this.capacity = capacity;
            Id = id;
            Prompt = prompt;
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            cancellation.CancelAfter(TimeSpan.FromMinutes(3));
        }

        public Guid Id { get; }
        public string? Prompt { get; }
        internal DateTimeOffset? EndedAt { get; set; }
        internal CancellationToken Token => cancellation.Token;
        internal bool Stopped => stopped;

        internal void Stop()
        {
            stopped = true;
            stopping ??= cancellation.CancelAsync();
        }

        internal async Task DisposeAsync()
        {
            try
            {
                if (stopping is not null) await stopping;
            }
            finally { cancellation.Dispose(); }
        }

        internal void Publish(AgentEvent update, bool terminal = false)
        {
            lock (gate)
            {
                if (events.Count == capacity)
                {
                    events.RemoveAt(0);
                    firstOffset++;
                }
                events.Add(update);
                if (terminal) terminalEvent = update;
                changed.TrySetResult();
                changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public RunStatus Status()
        {
            lock (gate)
                return new(Id, Prompt, firstOffset, firstOffset + events.Count, terminalEvent);
        }

        public async IAsyncEnumerable<AgentEvent> ReadAsync(int offset, [EnumeratorCancellation] CancellationToken disconnected)
        {
            var index = offset;
            while (true)
            {
                AgentEvent[] batch;
                Task next;
                bool complete;
                lock (gate)
                {
                    var end = firstOffset + events.Count;
                    if (index < firstOffset || index > end)
                        throw new RunCursorException(firstOffset, end);
                    batch = [.. events.GetRange(index - firstOffset, Math.Min(128, end - index))];
                    index += batch.Length;
                    next = changed.Task;
                    complete = terminalEvent is not null && index == end;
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

public sealed record RunStatus(Guid Id, string? Prompt, int FirstOffset, int NextOffset, AgentEvent? Terminal);

public sealed class RunCursorException(int firstOffset, int nextOffset) : Exception("Run event cursor is outside the retained window.")
{
    public int FirstOffset { get; } = firstOffset;
    public int NextOffset { get; } = nextOffset;
}

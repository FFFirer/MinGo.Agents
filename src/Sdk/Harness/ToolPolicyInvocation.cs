using System.Text.Json;
using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

// Middleware may transform arguments only before reaching TerminalAsync. The terminal waits for
// Core to checkpoint the frozen intent. Resume bypasses middleware and uses that saved intent.
internal sealed class ToolPolicyInvocation(ToolExecution execution, AgentTool tool, bool? approved,
    Func<ToolExecution, CancellationToken, Task> checkpoint, HarnessPipeline pipeline,
    Guid sessionId, Guid runId, string? stageId, Func<ToolCall, bool>? legacyApproval, CancellationToken ct) : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource dispatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ToolExecution state = execution;
    private ToolAuthorization permission;
    private Task<ToolExecution> completion = null!;
    private bool terminal;
    private int started;

    internal static async Task<PreparedToolExecution> PrepareAsync(ToolExecution execution, AgentTool tool, bool? approved,
        Func<ToolExecution, CancellationToken, Task> checkpoint, HarnessPipeline pipeline,
        Guid sessionId, Guid runId, string? stageId, Func<ToolCall, bool>? legacyApproval, CancellationToken ct)
    {
        var invocation = new ToolPolicyInvocation(execution, tool, approved, checkpoint, pipeline,
            sessionId, runId, stageId, legacyApproval, ct);
        invocation.completion = invocation.RunAsync();
        try
        {
            await invocation.ready.Task.WaitAsync(ct);
            return new(invocation.state, invocation.permission == ToolAuthorization.RequireApproval,
                invocation.permission == ToolAuthorization.Deny, invocation.ExecuteAsync, invocation.DisposeAsync);
        }
        catch { await invocation.DisposeAsync(); throw; }
    }

    private ToolInvocation Invocation => new(sessionId, runId, stageId,
        state.OperationId, state.Call with { ThoughtSignature = null }, state.ArgumentsHash!);

    private async Task FreezeAsync(JsonElement args)
    {
        ToolArguments.Validate(args, tool.Definition.Parameters);
        var arguments = args.GetRawText();
        var hash = ToolArguments.Hash(arguments);
        if (state.Prepared && state.ArgumentsHash != hash) throw new HarnessPolicyException("approval_arguments_changed");
        state = state with { Call = state.Call with { Arguments = arguments }, Prepared = true, ArgumentsHash = hash };
        permission = approved is { } decision ? decision ? ToolAuthorization.Allow : ToolAuthorization.Deny
            : await pipeline.AuthorizeAsync(Invocation, legacyApproval, lifetime.Token);
        ready.TrySetResult();
    }

    private async ValueTask<string> TerminalAsync(JsonElement arguments, CancellationToken token)
    {
        terminal = true;
        var frozen = arguments.Clone();
        await FreezeAsync(frozen);
        await dispatch.Task.WaitAsync(lifetime.Token);
        lifetime.Token.ThrowIfCancellationRequested();
        if (permission != ToolAuthorization.Allow) throw new HarnessPolicyException("dispatch_without_permission");
        ToolResult original;
        try { original = new(await tool.Execute(frozen, token)); }
        catch (ToolOutcomeUnknownException)
        {
            state = state with { Status = "unknown", Result = null, EndedAt = DateTimeOffset.UtcNow };
            await checkpoint(state, lifetime.Token);
            throw;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) { original = new(error.Message, true); }
        await SaveOriginalAsync(original);
        return original.Content;
    }

    private async Task SaveOriginalAsync(ToolResult original)
    {
        if (original.Content is null) throw new HarnessPolicyException("empty_tool_result");
        state = state with
        {
            OriginalResult = original.Content, OriginalIsError = original.IsError,
            Result = null, Status = "projecting", EndedAt = DateTimeOffset.UtcNow
        };
        await checkpoint(state, lifetime.Token);
    }

    private async Task<ToolExecution> RunAsync()
    {
        try
        {
            string result;
            if (state.OriginalResult is { } saved)
            {
                if (!state.Prepared || state.ArgumentsHash != ToolArguments.Hash(state.Call.Arguments))
                    throw new HarnessPolicyException("saved_arguments_changed");
                if (state.ProjectionInput is null) throw new HarnessPolicyException("result_postprocessing_incomplete");
                permission = ToolAuthorization.Allow;
                ready.TrySetResult();
                await dispatch.Task.WaitAsync(lifetime.Token);
                result = state.ProjectionInput;
            }
            else
            {
                if (approved == true && !state.Prepared) throw new HarnessPolicyException("approval_intent_missing");
                using var document = JsonDocument.Parse(state.Call.Arguments);
                result = state.Prepared
                    ? await TerminalAsync(document.RootElement, lifetime.Token)
                    : await pipeline.Wrap(tool with { Execute = TerminalAsync }).Execute(document.RootElement, lifetime.Token);
                // Middleware cannot turn a physically uncertain outcome into a confirmed result.
                if (state.Status == "unknown") return state;
                if (!terminal)
                {
                    // A middleware short circuit has no physical side effect, but still passes policy.
                    await FreezeAsync(document.RootElement);
                    await dispatch.Task.WaitAsync(lifetime.Token);
                    await SaveOriginalAsync(new(result));
                }
                state = state with { ProjectionInput = result };
                await checkpoint(state, lifetime.Token);
            }
            var visible = await pipeline.ProjectAsync(Invocation, new(result, state.OriginalIsError), lifetime.Token);
            return state with { Result = visible.Content, Status = visible.IsError ? "failed" : "completed" };
        }
        catch (ToolOutcomeUnknownException) when (state.Status == "unknown") { return state; }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            ready.TrySetCanceled(lifetime.Token);
            throw;
        }
        catch (Exception error)
        {
            var failure = error as HarnessPolicyException ?? new HarnessPolicyException("tool_policy");
            ready.TrySetException(failure);
            throw failure;
        }
    }

    private async Task<ToolExecution> ExecuteAsync(CancellationToken token)
    {
        if (Interlocked.Exchange(ref started, 1) != 0 || permission != ToolAuthorization.Allow)
            throw new HarnessPolicyException("duplicate_or_unapproved_dispatch");
        using var cancellation = token.Register(() => lifetime.Cancel());
        if (state.OriginalResult is null) state = state with { Status = "running", StartedAt = DateTimeOffset.UtcNow };
        dispatch.TrySetResult();
        return await completion;
    }
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!completion.IsCompleted) await lifetime.CancelAsync();
        }
        finally
        {
            try { await completion; }
            catch (Exception) { /* Caller observes preparation/dispatch failure; disposal only drains. */ }
            finally { lifetime.Dispose(); }
        }
    }
}

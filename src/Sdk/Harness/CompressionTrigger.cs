using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

/// <summary>Pre-run context compression decision, event emission and failed-preflight cleanup.</summary>
internal sealed class CompressionTrigger(ISessionStore store, RuntimeRegistrations registrations,
    HarnessOptions options, HarnessPipeline pipeline)
{
    public async IAsyncEnumerable<AgentEvent> RunAsync(RunState state, AgentDiagnostics.DiagnosticOperation trace,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (state.Run is not { } run || state.Session is not { } session || state.Preset is not { } preset ||
            state.AllowedTools is not { } allowedTools) yield break;
        if (!SessionContextManager.ShouldCompress(session, state.History[^1], preset, allowedTools, run)) yield break;
        var manager = new SessionContextManager(store, registrations, options, pipeline);
        yield return new AgentEvent("context_compression_start");
        var compression = await manager.CompressAsync(session, "threshold", ct, trace.Context, run.Id);
        state.Session = compression.Session;
        state.CommittedRevision = compression.Session.Revision;
        state.History.Clear();
        state.History.AddRange(compression.Session.Messages);
        state.History.Add(new AgentMessage("user", state.Input) { Attachments = state.Attachments });
        yield return new AgentEvent(compression.Error is null ? "context_compression_completed" : "context_compression_failed")
            { ContextOperation = compression.Session.ContextOperations.Last() };
        if (compression.Error is not null)
        {
            // Admission is durable before a summary can call the model. If that
            // preflight fails normally, retain its independent evidence but do not
            // publish an ordinary Run that never started.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var cleaned = await store.CommitAsync(
                compression.Session with { Runs = compression.Session.Runs.Where(item => item.Id != run.Id).ToArray() },
                state.CommittedRevision!.Value, cleanup.Token);
            state.Session = cleaned;
            state.CommittedRevision = cleaned.Revision;
            state.Saved = true;
            ExceptionDispatchInfo.Capture(compression.Error).Throw();
        }
    }
}

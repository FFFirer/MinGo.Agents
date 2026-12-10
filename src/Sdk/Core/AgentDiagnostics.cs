using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;

namespace MinGo.Agents.Core;

public enum AgentOperation { Run, Model, Tool, Compaction }

/// <summary>Content-free completion evidence; intentionally excludes model/tool names and upstream IDs.</summary>
public sealed record AgentDiagnosticCompletion(string Operation, string Status, Guid SessionId, Guid? RunId,
    Guid? ModelCallId, Guid? ContextOperationId, string? ToolId, double DurationMs, ModelUsage? Usage);

public static partial class AgentDiagnostics
{
    private static readonly Meter Meter = new(SourceName);
    private static readonly Histogram<double> ModelDuration = Meter.CreateHistogram<double>("gen_ai.client.operation.duration", "s");
    private static readonly Histogram<long> Tokens = Meter.CreateHistogram<long>("gen_ai.client.token.usage", "{token}");
    private static readonly Counter<long> ToolCount = Meter.CreateCounter<long>("mingo.tool.executions");
    private static readonly Histogram<double> ToolDuration = Meter.CreateHistogram<double>("mingo.tool.duration", "s");
    public static DiagnosticListener Completions { get; } = new(SourceName + ".Completions");
    private static readonly long[] Active = new long[4];
    private static readonly Counter<long> UnknownUsage = Meter.CreateCounter<long>("mingo.model.usage.unknown");
    private static readonly Counter<long> LedgerErrors = Meter.CreateCounter<long>("mingo.model.ledger.errors");
    private static readonly ObservableGauge<long> ActiveOperations = Meter.CreateObservableGauge("mingo.operations.active", ObserveActive);
    private static IEnumerable<Measurement<long>> ObserveActive() => Enumerable.Range(0, Active.Length)
        .Select(index => new Measurement<long>(Interlocked.Read(ref Active[index]), new KeyValuePair<string, object?>("operation", ((AgentOperation)index).ToString().ToLowerInvariant())));

    public static DiagnosticOperation Start(AgentOperation operation, Guid sessionId, Guid? runId = null,
        Guid? modelCallId = null, Guid? contextOperationId = null, ActivityContext? parent = null, string? toolOperationId = null,
        int? stageIndex = null, int? attempt = null, bool compaction = false) =>
        new(operation, sessionId, runId, modelCallId, contextOperationId, parent, toolOperationId, stageIndex, attempt, compaction);

    public static void RecordLedgerError(Guid sessionId, Guid? runId, Guid? callId, Guid? contextOperationId)
    {
        try { LedgerErrors.Add(1); } catch { }
        Emit(new("ledger", "failed", sessionId, runId, callId, contextOperationId, null, 0, null));
    }
    private static void Emit(AgentDiagnosticCompletion completion)
    { try { if (Completions.IsEnabled("completed")) Completions.Write("completed", completion); } catch { } }
    public static void RecordModelCall(ModelCall call) { try { Record(call); } catch { } }
    public static void RecordToolExecution(ToolExecution tool) { try { Record(tool); } catch { } }
    private static string Status(string value) => value is "running" or "completed" or "failed" or "cancelled" or "interrupted" or
        "paused" or "waiting_for_human" or "needs_reconciliation" or "unknown" or "denied" or "skipped" or "context_limit" or "truncated" ? value : "unknown";

    public sealed class DiagnosticOperation : IDisposable
    {
        private readonly AgentOperation operation;
        private readonly Guid sessionId;
        private Guid? runId;
        private readonly Guid? callId, contextOperationId;
        private readonly string? toolId;
        private readonly Activity? activity;
        private readonly long started = Stopwatch.GetTimestamp();
        private string status = "interrupted";
        private ModelUsage? usage;
        private int disposed;
        public ActivityContext? Context => activity?.Context;
        public string? SpanId => activity?.SpanId.ToString();
        public string? TraceId => activity?.TraceId.ToString();
        internal DiagnosticOperation(AgentOperation operation, Guid sessionId, Guid? runId, Guid? callId, Guid? contextOperationId,
            ActivityContext? parent, string? toolOperationId, int? stageIndex, int? attempt, bool compaction)
        {
            this.operation = operation; this.sessionId = sessionId; this.runId = runId; this.callId = callId; this.contextOperationId = contextOperationId;
            toolId = toolOperationId is null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(toolOperationId)));
            Interlocked.Increment(ref Active[(int)operation]);
            var name = operation switch { AgentOperation.Run => "invoke_agent", AgentOperation.Model => "chat", AgentOperation.Tool => "execute_tool", _ => "compress_context" };
            try
            {
                activity = Source.StartActivity(name, operation == AgentOperation.Model ? ActivityKind.Client : ActivityKind.Internal,
                    parent ?? Activity.Current?.Context ?? default);
                activity?.SetTag("mingo.operation", operation.ToString().ToLowerInvariant());
                activity?.SetTag("gen_ai.conversation.id", sessionId.ToString());
                SetRunId(runId);
                activity?.SetTag("mingo.model_call.id", callId?.ToString());
                activity?.SetTag("mingo.context_operation.id", contextOperationId?.ToString());
                activity?.SetTag("mingo.tool.operation.id", toolId);
                activity?.SetTag("mingo.stage.index", stageIndex);
                activity?.SetTag("mingo.attempt", attempt);
                if (operation == AgentOperation.Model) activity?.SetTag("mingo.purpose", compaction ? "compaction" : "inference");
            }
            catch { /* Diagnostics never owns business execution. */ }
        }
        public void SetRunId(Guid? value) { runId = value; activity?.SetTag("mingo.run.id", value?.ToString()); }
        public void Complete(string value, ModelUsage? usage = null) { status = Status(value); this.usage = usage; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            Interlocked.Decrement(ref Active[(int)operation]);
            var previous = Activity.Current;
            try
            {
                activity?.SetTag("mingo.status", status);
                activity?.SetTag("gen_ai.usage.input_tokens", usage?.Input);
                activity?.SetTag("gen_ai.usage.output_tokens", usage?.Output);
                if (status is "failed" or "unknown") activity?.SetStatus(ActivityStatusCode.Error);
                if (activity is not null) Activity.Current = activity;
                Emit(new(operation.ToString().ToLowerInvariant(), status, sessionId, runId, callId, contextOperationId, toolId,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds, usage));
            }
            catch { }
            finally { Activity.Current = previous; try { activity?.Dispose(); } catch { } }
        }
    }
}

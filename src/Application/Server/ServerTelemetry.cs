using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MinGo.Agents.Core;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

/// <summary>Optional, dedicated content-free telemetry pipeline. No application ILogger or HTTP auto-instrumentation is exported.</summary>
internal sealed class ServerTelemetry : IDisposable, IObserver<KeyValuePair<string, object?>>
{
    internal sealed class Options
    {
        public bool Enabled { get; set; }
        public bool Traces { get; set; } = true;
        public bool Metrics { get; set; } = true;
        public bool Logs { get; set; } = true;
        public string Endpoint { get; set; } = "http://127.0.0.1:4318";
        public double SampleRatio { get; set; } = 1;
        public int QueueSize { get; set; } = 2048;
        public int BatchSize { get; set; } = 256;
        public int IntervalMs { get; set; } = 1000;
        public int ExportTimeoutMs { get; set; } = 1000;
        public int ShutdownTimeoutMs { get; set; } = 5000;
    }
    internal sealed record QueueState(int Capacity, int BatchSize);
    private readonly Options options;
    private readonly TracerProvider? traces;
    private readonly MeterProvider? metrics;
    private readonly ILoggerFactory? logFactory;
    private readonly ILogger? logger;
    private readonly BatchActivityExportProcessor? traceBatch;
    private readonly BatchLogRecordExportProcessor? logBatch;
    private readonly IDisposable? subscription;
    private int disposed;
    internal QueueState TraceQueue => new(options.QueueSize, options.BatchSize);
    internal QueueState LogQueue => new(options.QueueSize, options.BatchSize);

    internal static ServerTelemetry? Start(IConfiguration configuration)
    {
        var section = configuration.GetSection("Agent:Telemetry");
        if (!section.GetValue<bool>("Enabled")) return null;
        // Experimental SDK retries introduce independent queues/disk storage outside this budget.
        if (Environment.GetEnvironmentVariable("OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY")?.Trim().ToLowerInvariant() is "disk" or "in_memory")
            throw new ArgumentException("Agent:Telemetry does not support experimental OTLP retry queues.");
        Options value;
        try { value = section.Get<Options>() ?? new(); }
        catch { throw new ArgumentException("Invalid Agent:Telemetry configuration."); }
        if (!Uri.TryCreate(value.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 ||
            !(endpoint.Scheme == "https" || endpoint.Scheme == "http" && endpoint.IsLoopback) ||
            !double.IsFinite(value.SampleRatio) || value.SampleRatio is < 0 or > 1 ||
            value.QueueSize is < 16 or > 65536 || value.BatchSize < 1 || value.BatchSize > value.QueueSize ||
            value.IntervalMs is < 100 or > 60000 || value.ExportTimeoutMs is < 100 or > 10000 || value.ShutdownTimeoutMs is < 500 or > 15000)
            throw new ArgumentException("Invalid Agent:Telemetry endpoint, sampling or bounded export settings.");
        return new(value);
    }
    private static ResourceBuilder Resource() => ResourceBuilder.CreateEmpty().AddService("MinGo.Agents.Server", serviceVersion: "1");
    private OtlpExporterOptions Exporter(string signal) => new()
    {
        Endpoint = new Uri(options.Endpoint.TrimEnd('/') + "/v1/" + signal), Protocol = OtlpExportProtocol.HttpProtobuf,
        Headers = "", TimeoutMilliseconds = options.ExportTimeoutMs, MaxRequestSizeBytes = 1024 * 1024, MaxResponseSizeBytes = 65536,
        HttpClientFactory = () => new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, MaxConnectionsPerServer = 1 })
            { Timeout = TimeSpan.FromMilliseconds(options.ExportTimeoutMs) }
    };
    private ServerTelemetry(Options options)
    {
        this.options = options;
        if (options.Traces)
        {
            traceBatch = new SafeTraceProcessor(new OtlpTraceExporter(Exporter("traces")), options);
            traces = Sdk.CreateTracerProviderBuilder().SetResourceBuilder(Resource()).AddSource(AgentDiagnostics.SourceName)
                .SetSampler(new TraceIdRatioBasedSampler(options.SampleRatio)).AddProcessor(traceBatch).Build();
        }
        if (options.Metrics)
        {
            string[] instruments = ["gen_ai.client.operation.duration", "gen_ai.client.token.usage", "mingo.tool.executions", "mingo.tool.duration",
                "mingo.operations.active", "mingo.model.usage.unknown", "mingo.model.ledger.errors"];
            metrics = Sdk.CreateMeterProviderBuilder().SetResourceBuilder(Resource()).AddMeter(AgentDiagnostics.SourceName)
                .AddView(instrument => instruments.Contains(instrument.Name) ? new MetricStreamConfiguration
                    { Description = "", CardinalityLimit = 32, TagKeys = ["operation", "purpose", "mingo.status", "gen_ai.token.type"] } : MetricStreamConfiguration.Drop)
                .AddReader(new PeriodicExportingMetricReader(new OtlpMetricExporter(Exporter("metrics")), options.IntervalMs, options.ExportTimeoutMs)).Build();
        }
        if (options.Logs)
        {
            logBatch = new(new OtlpLogExporter(Exporter("logs")), options.QueueSize, options.IntervalMs, options.ExportTimeoutMs, options.BatchSize);
            logFactory = LoggerFactory.Create(logging => logging.ClearProviders().SetMinimumLevel(LogLevel.Information).AddOpenTelemetry(settings =>
            {
                settings.SetResourceBuilder(Resource()); settings.IncludeFormattedMessage = false; settings.IncludeScopes = false;
                settings.ParseStateValues = true; settings.AddProcessor(logBatch);
            }));
            logger = logFactory.CreateLogger("MinGo.Agents.Operations");
            subscription = AgentDiagnostics.Completions.Subscribe(this, key => key == "completed");
        }
    }
    public void OnNext(KeyValuePair<string, object?> value)
    {
        if (Volatile.Read(ref disposed) != 0 || value.Value is not AgentDiagnosticCompletion item) return;
        if (item.Operation is not ("run" or "model" or "tool" or "compaction" or "ledger") ||
            item.Status is not ("running" or "completed" or "failed" or "cancelled" or "interrupted" or "paused" or "waiting_for_human" or "needs_reconciliation" or "unknown" or "denied" or "skipped" or "context_limit" or "truncated")) return;
        try
        {
            var fields = new List<KeyValuePair<string, object?>>
            { new("operation", item.Operation), new("status", item.Status), new("session_id", item.SessionId.ToString()), new("duration_ms", item.DurationMs) };
            void Add(string key, object? data) { if (data is not null) fields.Add(new(key, data)); }
            Add("run_id", item.RunId?.ToString()); Add("model_call_id", item.ModelCallId?.ToString());
            Add("context_operation_id", item.ContextOperationId?.ToString());
            if (item.ToolId is { Length: 64 } hash && hash.All(char.IsAsciiHexDigit)) Add("tool_id", hash);
            Add("input_tokens", item.Usage?.Input); Add("output_tokens", item.Usage?.Output);
            logger!.Log(LogLevel.Information, new EventId(8001, "AgentOperationCompleted"), fields, null, static (_, _) => "Agent operation completed");
        }
        catch { /* Exporters and observers cannot change execution/ledger outcomes. */ }
    }
    public void OnError(Exception error) { }
    public void OnCompleted() { }
    internal bool Flush()
    {
        var clock = Stopwatch.StartNew();
        int Remaining() => Math.Max(0, options.ShutdownTimeoutMs - (int)clock.ElapsedMilliseconds);
        var success = traces?.ForceFlush(Remaining()) ?? true;
        success &= metrics?.ForceFlush(Remaining()) ?? true;
        success &= logBatch?.ForceFlush(Remaining()) ?? true;
        return success;
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        subscription?.Dispose();
        var clock = Stopwatch.StartNew();
        int Remaining() => Math.Max(0, options.ShutdownTimeoutMs - (int)clock.ElapsedMilliseconds);
        // One total deadline; an unresponsive collector cannot hold host shutdown.
        var closing = Task.Run(() =>
        {
            try
            {
                traces?.Shutdown(Remaining()); metrics?.Shutdown(Remaining()); logBatch?.Shutdown(Remaining());
                traces?.Dispose(); metrics?.Dispose(); logFactory?.Dispose();
            }
            catch { }
        });
        try { closing.Wait(options.ShutdownTimeoutMs); } catch { }
    }
    private sealed class SafeTraceProcessor(OtlpTraceExporter exporter, Options options)
        : BatchActivityExportProcessor(exporter, options.QueueSize, options.IntervalMs, options.ExportTimeoutMs, options.BatchSize)
    {
        public override void OnEnd(Activity activity)
        {
            // Extensions may attach exception events/links containing private payloads.
            // Drop such spans rather than serializing opaque event or link data.
            if (activity.Events.Any() || activity.Links.Any()) return;
            foreach (var tag in activity.TagObjects.ToArray()) if (!Allowed(tag.Key, tag.Value)) activity.SetTag(tag.Key, null);
            activity.TraceStateString = null;
            activity.DisplayName = activity.OperationName is "invoke_agent" or "chat" or "execute_tool" or "compress_context" ? activity.OperationName : "agent_operation";
            activity.SetStatus(activity.Status, null);
            base.OnEnd(activity);
        }
        private static bool Allowed(string key, object? value)
        {
            if (key is "gen_ai.conversation.id" or "mingo.run.id" or "mingo.model_call.id" or "mingo.context_operation.id")
                return value is string text && Guid.TryParseExact(text, "D", out _);
            if (key == "mingo.tool.operation.id") return value is string hash && hash.Length == 64 && hash.All(char.IsAsciiHexDigit);
            if (key == "mingo.operation") return value is "run" or "model" or "tool" or "compaction";
            if (key == "mingo.purpose") return value is "inference" or "compaction";
            if (key == "mingo.status") return value is "running" or "completed" or "failed" or "cancelled" or "interrupted" or "paused" or "waiting_for_human" or "needs_reconciliation" or "unknown" or "denied" or "skipped" or "context_limit" or "truncated";
            if (key is "mingo.stage.index" or "mingo.attempt" or "gen_ai.usage.input_tokens" or "gen_ai.usage.output_tokens")
                return value is int or long && Convert.ToInt64(value, CultureInfo.InvariantCulture) >= 0;
            return false;
        }
    }
}

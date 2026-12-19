using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;

internal static class TelemetryContracts
{
    private static void Print(object value) { Console.WriteLine(JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web))); Console.Out.Flush(); }
    public static async Task ProbeAsync(string endpoint, string mode)
    {
        // Disabled export must not construct exporters or validate unused endpoints.
        if (ServerTelemetry.Start(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Agent:Telemetry:Enabled"] = "false", ["Agent:Telemetry:Endpoint"] = "invalid" }).Build()) is not null)
            throw new Exception("Disabled telemetry was activated.");
        var retry = Environment.GetEnvironmentVariable("OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY");
        try
        {
            Environment.SetEnvironmentVariable("OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY", "disk");
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Agent:Telemetry:Enabled"] = "true" }).Build();
            try { using var rejected = ServerTelemetry.Start(config); throw new Exception("Unbounded retry override accepted."); }
            catch (ArgumentException) { }
        }
        finally { Environment.SetEnvironmentVariable("OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY", retry); }
        foreach (var invalid in new[] { ("Endpoint", "http://example.com"), ("Endpoint", "http://secret@127.0.0.1"),
            ("Endpoint", endpoint + "?secret=PRIVATE-KEY"), ("SampleRatio", "NaN"), ("QueueSize", "0"), ("BatchSize", "65537"),
            ("ExportTimeoutMs", "0"), ("ShutdownTimeoutMs", "-1") })
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["Agent:Telemetry:Enabled"] = "true", ["Agent:Telemetry:" + invalid.Item1] = invalid.Item2 }).Build();
            try { using var rejected = ServerTelemetry.Start(config); throw new Exception("Invalid telemetry configuration accepted."); }
            catch (ArgumentException error) { if (error.Message.Contains("PRIVATE-")) throw new Exception("Configuration error leaked private input."); }
        }
        var settings = new Dictionary<string, string?>
        {
            ["Agent:Telemetry:Enabled"] = mode == "disabled" ? "false" : "true", ["Agent:Telemetry:Endpoint"] = endpoint,
            ["Agent:Telemetry:SampleRatio"] = mode == "unsampled" ? "0" : "1", ["Agent:Telemetry:QueueSize"] = "16",
            ["Agent:Telemetry:BatchSize"] = "8", ["Agent:Telemetry:IntervalMs"] = mode == "shutdown" ? "60000" : "200",
            // Cold-start exporters may spend more than 300 ms initializing HTTP on Windows.
            // Only the fault probe keeps the 300 ms timeout; normal modes use the same 1500 ms
            // timeout as shutdown while all modes keep the same 2000 ms total shutdown deadline.
            ["Agent:Telemetry:ExportTimeoutMs"] = mode == "fault" ? "300" : "1500", ["Agent:Telemetry:ShutdownTimeoutMs"] = "2000"
        };
        using var telemetry = ServerTelemetry.Start(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        var active = new Dictionary<string, long>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meter) => { if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == "mingo.operations.active") meter.EnableMeasurementEvents(instrument); }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        { foreach (var tag in tags) if (tag.Key == "operation") lock (active) active[tag.Value!.ToString()!] = value; });
        listener.Start();
        var provider = new Fake(); var ledger = new FaultLedger();
        var runtime = new HarnessBuilder().AddModels([new("PRIVATE-PROVIDER", provider)], [new("model", "PRIVATE-PROVIDER", "PRIVATE-MODEL")])
            .AddTools([new(new("effect", "PRIVATE-TOOL-DESCRIPTION", JsonSerializer.SerializeToElement(new { type = "object" })), (_, _) =>
            { provider.Effects++; return ValueTask.FromResult("PRIVATE-RESULT"); })])
            .AddPreset(new("plain", "PRIVATE-PLAN", "PRIVATE-INSTRUCTIONS", ["effect"], 3))
            .AddPreset(new("stages", "PRIVATE-STAGES", "", [], 0) { Stages = [new("first", "PRIVATE-FIRST", "", [], 0), new("second", "PRIVATE-SECOND", "", [], 0)] })
            .Build(new InMemorySessionStore(), new() { ModelCalls = ledger });
        await runtime.InitializeModelCallsAsync();
        Print(new { ready = true });
        while (await Console.In.ReadLineAsync() is { } command)
        {
            if (command == "stop")
            {
                var clock = Stopwatch.StartNew(); telemetry?.Dispose(); Print(new { stopped = true, elapsedMs = clock.ElapsedMilliseconds }); break;
            }
            if (command == "flush") { Print(new { flushed = telemetry?.Flush() ?? true }); continue; }
            if (command.StartsWith("burst "))
            {
                var clock = Stopwatch.StartNew(); var count = int.Parse(command[6..]);
                for (var i = 0; i < count; i++)
                { using var operation = AgentDiagnostics.Start(AgentOperation.Run, Guid.NewGuid()); operation.Complete("completed"); }
                Print(new { count, elapsedMs = clock.ElapsedMilliseconds, traceQueue = telemetry?.TraceQueue, logQueue = telemetry?.LogQueue }); continue;
            }
            if (command == "poison")
            {
                using (var operation = AgentDiagnostics.Start(AgentOperation.Run, Guid.NewGuid()))
                {
                    Activity.Current?.SetTag("PRIVATE-ATTRIBUTE", "PRIVATE-CREDENTIAL");
                    if (Activity.Current is { } activity) { activity.DisplayName = "PRIVATE-NAME"; activity.TraceStateString = "private=PRIVATE-TRACE-STATE"; activity.SetStatus(ActivityStatusCode.Error, "PRIVATE-EXCEPTION"); }
                    operation.Complete("completed");
                }
                using (var operation = AgentDiagnostics.Start(AgentOperation.Run, Guid.NewGuid()))
                { Activity.Current?.AddEvent(new("PRIVATE-EVENT")); operation.Complete("completed"); }
                AgentDiagnostics.Completions.Write("completed", new AgentDiagnosticCompletion("PRIVATE-OPERATION", "PRIVATE-STATUS", Guid.NewGuid(), null, null, null, "PRIVATE-TOOL", 0, null));
                Print(new { poisoned = true }); continue;
            }
            provider.Mode = command; ledger.Fail = command == "ledger-fault";
            var session = await runtime.CreateAsync("model", "PRIVATE-TITLE", command == "stages" ? "stages" : "plain");
            string? errorType = null;
            try
            {
                using var stop = new CancellationTokenSource();
                var task = Drain(runtime.RunAsync(session.Id, "PRIVATE-PROMPT PRIVATE-CREDENTIAL", ct: stop.Token));
                if (command == "cancel") { await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); stop.Cancel(); }
                await task;
                if (command == "summary")
                {
                    await Drain(runtime.RunAsync(session.Id, "PRIVATE-PROMPT recent question"));
                    await runtime.CompressContextAsync(session.Id);
                }
            }
            catch (Exception error) { errorType = error.GetType().Name; }
            ledger.Fail = false;
            listener.RecordObservableInstruments();
            var entries = await ledger.Inner.ListAsync(session.Id);
            var saved = (await runtime.GetAsync(session.Id))!;
            Print(new
            {
                sessionId = session.Id, runIds = saved.Runs.Select(run => run.Id), callCount = entries.Length, effects = provider.Effects, errorType,
                calls = entries.Select(entry => new { id = entry.Call.Id, entry.RunId, entry.ContextOperationId, entry.Call.SpanId, entry.Call.Purpose, entry.Call.Status, entry.Call.Usage }).ToArray(),
                active = new Dictionary<string, long>(active), traceQueue = telemetry?.TraceQueue, logQueue = telemetry?.LogQueue
            });
        }
    }
    private static async Task Drain(IAsyncEnumerable<AgentEvent> events) { await foreach (var _ in events) { } }
    private sealed class FaultLedger : IModelCallStore
    {
        public bool Fail;
        public InMemoryModelCallStore Inner { get; } = new();
        public Task<ModelCallEntry[]> ListAsync(Guid? sessionId = null, CancellationToken ct = default) => Inner.ListAsync(sessionId, ct);
        public Task UpsertAsync(ModelCallEntry entry, CancellationToken ct = default) => Fail ? throw new IOException("PRIVATE-LEDGER-ERROR") : Inner.UpsertAsync(entry, ct);
    }
    private sealed class Fake : IModelProvider
    {
        public string Mode = "flow"; public int Effects;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ModelContextLimits ContextLimits => new(8192, 512);
        public async Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct)
        {
            if (Mode is "cancel" or "failure")
            {
                if (request.ObserveResponse is { } observe) await observe(new(new(7, null), "PRIVATE-RESPONSE-MODEL", "PRIVATE-UPSTREAM-ID"), ct);
                if (Mode == "failure") throw new IOException("PRIVATE-MODEL-ERROR");
                Entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct);
            }
            var summary = request.SystemPrompt?.StartsWith("Summarize conversation") == true;
            if (!summary && Mode is "flow" or "unknown" && !request.Messages.Any(message => message.Role == "tool"))
                return new("assistant", "") { Calls = [new("PRIVATE-UPSTREAM-CALL-ID", "effect", "{\"value\":\"PRIVATE-ARGUMENT\"}") { ThoughtSignature = "PRIVATE-CONTINUATION" }], ModelResponse = new(Mode == "unknown" ? null : new(10, 3), "PRIVATE-RESPONSE-MODEL", "PRIVATE-UPSTREAM-ID") };
            return new("assistant", summary ? "short summary" : new string('x', 700))
            { ModelResponse = new(Mode == "unknown" ? null : new(10, 3), "PRIVATE-RESPONSE-MODEL", "PRIVATE-UPSTREAM-ID", "stop") };
        }
    }
}

using MinGo.Agents.Providers;
using MinGo.Agents.Hosting;
using MinGo.Agents.Harness;
using System.Text.Json;
using MinGo.Agents.Core;

var model = Environment.GetEnvironmentVariable("MINGO_MODEL_ID");
if (!Uri.TryCreate(Environment.GetEnvironmentVariable("MINGO_MODEL_ENDPOINT"), UriKind.Absolute, out var endpoint) ||
    endpoint.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(model) || args.Length == 0)
{
    Console.Error.WriteLine("Set MINGO_MODEL_ENDPOINT and MINGO_MODEL_ID, then pass one or more prompts.");
    return;
}

using var http = new HttpClient();
var enableTools = Environment.GetEnvironmentVariable("MINGO_ENABLE_TOOLS") == "1";
var provider = new OpenAiCompatibleProvider(model, http, endpoint,
    Environment.GetEnvironmentVariable("MINGO_MODEL_API_KEY")) { EnableTools = enableTools };
var store = new FileSessionStore(Path.Combine(AppContext.BaseDirectory, "harness-sessions"));
var hostTool = new AgentTool(
    new("host_name", "Get the display name of the embedding application.",
        JsonSerializer.SerializeToElement(new { type = "object", properties = new Dictionary<string, object>() })),
    (_, _) => ValueTask.FromResult("MinGo Embedded"));
var agent = new AgentRuntime(store, [new ModelProviderRegistration("compatible", provider)],
    [new AgentModel(model, "compatible", model)],
    tools: [AgentTool.UtcTime, hostTool],
    harnesses: [new HarnessDefinition("embedded", "Embedded", "", ["utc_time", "host_name"], 8)],
    options: new HarnessOptions { ModelCalls = new FileModelCallStore(Path.Combine(AppContext.BaseDirectory, "model-calls")) });
await agent.InitializeModelCallsAsync();


using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

var host = new RunHost(agent, stop.Token);
var session = await host.CreateAsync(model, "Embedded sample", "embedded");

foreach (var prompt in args)
{
    Console.WriteLine($"> {prompt}");
    try
    {
        var executionId = Guid.NewGuid();
        if (!host.Submit(session.Id, executionId, prompt))
            throw new InvalidOperationException("The host could not accept the run.");
        var execution = host.Find(session.Id, executionId)!;
        await foreach (var update in execution.ReadAsync(0, stop.Token))
        {
            if (update.Type == "error") Console.Error.WriteLine(update.Text);
            if (update.Type == "delta") Console.Write(update.Text);
            if (update.Type == "tool") Console.WriteLine($"[{update.Text}]");
        }
        Console.WriteLine();
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
}

var saved = await host.GetAsync(session.Id);
Console.WriteLine($"Session {saved!.Id} saved {saved.Messages.Count} messages.");

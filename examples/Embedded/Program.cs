using MinGo.Agents.Core;

var store = new FileSessionStore(Path.Combine(AppContext.BaseDirectory, "sessions"));
var agent = new AgentRuntime(store, [new DemoProvider()], [new AgentModel("demo", "demo", "Demo")]);
var session = await agent.CreateAsync("demo", "Embedded sample");

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

foreach (var prompt in args.Length == 0 ? new[] { "Hello from the host process", "/time" } : args)
{
    Console.WriteLine($"> {prompt}");
    try
    {
        await foreach (var update in agent.RunAsync(session.Id, prompt, stop.Token))
        {
            if (update.Type == "delta") Console.Write(update.Text);
            if (update.Type == "tool") Console.WriteLine($"[{update.Text}]");
        }
        Console.WriteLine();
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
}

var saved = await agent.GetAsync(session.Id);
Console.WriteLine($"Session {saved!.Id} saved {saved.Messages.Count} messages.");

using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;

try
{
    var root = args[1]; Directory.CreateDirectory(root);
    var runtime = new HarnessBuilder().AddModels([new("fixture", new Model())], [new("fixture", "fixture", "fixture")])
        .AddTools([new(new("effect", "effect", JsonSerializer.Deserialize<JsonElement>("{\"type\":\"object\"}")),
            async (_, ct) => { await File.AppendAllTextAsync(Path.Combine(root, "effects"), "once\n", ct); return "ok"; })])
        .AddPreset(new("legacy", "Legacy", "", ["effect"], 3)).RequireApproval(args[0] == "reject-changed" ? ChangedApproval : OriginalApproval)
        .Build(new FileSessionStore(Path.Combine(root, "sessions")));
    if (args[0] == "seed")
    {
        var session = await runtime.CreateAsync("fixture", null, "legacy");
        await foreach (var _ in runtime.RunAsync(session.Id, "persist legacy approval")) { }
        await File.WriteAllTextAsync(Path.Combine(root, "session"), session.Id.ToString());
        Console.WriteLine("legacy approval saved");
    }
    else
    {
        var id = Guid.Parse(await File.ReadAllTextAsync(Path.Combine(root, "session")));
        var run = (await runtime.GetAsync(id))!.Runs.Single();
        try
        {
            await foreach (var _ in runtime.DecideAsync(id, run.Id, new(run.ApprovalId!.Value, run.Revision, true))) { }
        }
        catch (InvalidOperationException) when (args[0] == "reject-changed")
        {
            if (File.Exists(Path.Combine(root, "effects"))) throw new Exception("Changed policy executed an old approval.");
            Console.WriteLine("changed host policy rejected before effect");
            return;
        }
        if (args[0] == "reject-changed") throw new Exception("Changed policy was accepted.");
        if ((await runtime.GetAsync(id))!.Runs.Single().Status != "completed" || File.ReadAllLines(Path.Combine(root, "effects")).Length != 1)
            throw new Exception("Legacy approval did not resume once.");
        Console.WriteLine("legacy approval resumed once with upgraded SDK");
    }
}
catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
static bool OriginalApproval(ToolCall call) => true;
static bool ChangedApproval(ToolCall call) => false;
sealed class Model : IModelProvider
{
    public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct) => Task.FromResult(
        request.Messages.Any(message => message.Role == "tool") ? new AgentMessage("assistant", "completed")
            : new AgentMessage("assistant", "") { Calls = [new("effect", "effect", "{}")] });
}

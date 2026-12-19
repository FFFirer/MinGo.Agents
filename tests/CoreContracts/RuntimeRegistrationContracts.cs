using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;

internal static class RuntimeRegistrationContracts
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }

    public static async Task VerifyAsync()
    {
        await ConcurrentPlansAsync();
        await ConcurrentReplacementAsync();
        Console.WriteLine("Runtime registrations: immutable snapshots, atomic replacement and concurrent plan/tool/catalog updates passed.");
    }

    private static async Task ConcurrentPlansAsync()
    {
        const int workers = 32;
        for (var round = 0; round < 20; round++)
        {
            var runtime = AgentRuntime.CreateDirect(new InMemorySessionStore(),
                [new("fake", new Probe())], [new("fake", "fake", "fake")], tools: [],
                harnesses: [new("base", "Base", "", [], 0)]);
            var tasks = await Release(workers, index =>
                runtime.Registrations.AddPlan(new("plan-" + index, "Plan " + index, "", [], 0)));
            await Task.WhenAll(tasks);
            var ids = runtime.ListHarnesses().Select(plan => plan.Id).ToArray();
            Check(ids.Length == workers + 1 && ids[0] == "base" &&
                Enumerable.Range(0, workers).All(index => ids.Contains("plan-" + index)),
                "Concurrent plan registration lost an update.");
        }
    }

    private static async Task ConcurrentReplacementAsync()
    {
        const int workers = 24;
        var profileTool = Tool("profile_only");
        for (var round = 0; round < 12; round++)
        {
            var runtime = ProfileRuntime(profileTool);
            var profile = runtime.ProfileRuntimes.Values.Single();
            Check(runtime.ListTools().Select(tool => tool.Name).SequenceEqual(["profile_only"]) &&
                profile.Registrations.Tools.Keys.SequenceEqual(["profile_only"]),
                "Profile runtime did not inherit its declared tool.");

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var toolTasks = Enumerable.Range(0, workers).Select(index => Task.Run(async () =>
            {
                await started.Task;
                for (var attempt = 0; attempt < 5; attempt++)
                    runtime.SetTools([Tool($"tool-{index}")]);
            })).ToArray();
            var planTasks = Enumerable.Range(0, 8).Select(index => Task.Run(async () =>
            {
                await started.Task;
                runtime.Registrations.AddPlan(new($"dynamic-{index}", $"Dynamic {index}", "", [], 0));
            })).ToArray();
            var catalogTasks = Enumerable.Range(0, 8).Select(index => Task.Run(async () =>
            {
                await started.Task;
                runtime.SetModelCatalog(new([new("fake", new Probe())],
                    [new($"model-{index}", "fake", $"model-{index}")]));
            })).ToArray();

            var stop = false;
            var observations = new List<string>();
            var reader = Task.Run(() =>
            {
                while (!Volatile.Read(ref stop))
                {
                    var names = runtime.ListTools().Select(tool => tool.Name).ToArray();
                    var valid = names.SequenceEqual(["profile_only"]) ||
                        names.Length == 2 && names.Contains("profile_only") &&
                        names.Any(name => name.StartsWith("tool-", StringComparison.Ordinal));
                    if (!valid) lock (observations) observations.Add(string.Join(",", names));
                }
            });

            started.SetResult();
            await Task.WhenAll(toolTasks.Concat(planTasks).Concat(catalogTasks));
            Volatile.Write(ref stop, true);
            await reader;
            Check(observations.Count == 0, "Readers observed partially replaced tool registrations: " + string.Join(" | ", observations));

            var rootTools = runtime.Registrations.Tools.Keys.Order(StringComparer.Ordinal).ToArray();
            var profileTools = profile.Registrations.Tools.Keys.Order(StringComparer.Ordinal).ToArray();
            Check(rootTools.Length == 1 && rootTools[0].StartsWith("tool-", StringComparison.Ordinal) &&
                profileTools.SequenceEqual(rootTools.Append("profile_only").Order(StringComparer.Ordinal)),
                "Concurrent tool replacement left root and profile runtimes inconsistent.");
            Check(runtime.ListTools().Select(tool => tool.Name).SequenceEqual(rootTools.Append("profile_only").Order(StringComparer.Ordinal)),
                "Tool listing diverged from the published snapshot.");

            var ids = runtime.ListHarnesses().Select(plan => plan.Id).ToArray();
            Check(Enumerable.Range(0, 8).All(index => ids.Contains($"dynamic-{index}")) && ids.Contains("general"),
                "Concurrent replacement lost a registered plan.");

            var rootModels = runtime.Models.Select(model => model.Id).ToArray();
            var profileModels = profile.Models.Select(model => model.Id).ToArray();
            Check(rootModels.Length == 1 && rootModels[0].StartsWith("model-", StringComparison.Ordinal) &&
                profileModels.SequenceEqual(rootModels),
                "Concurrent catalog replacement left root and profile runtimes inconsistent.");
        }
    }

    private static async Task<Task[]> Release(int workers, Action<int> action)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, workers).Select(index => Task.Run(async () =>
        {
            await started.Task;
            action(index);
        })).ToArray();
        started.SetResult();
        await Task.Yield();
        return tasks;
    }

    private static AgentRuntime ProfileRuntime(AgentTool profileTool)
    {
        var schema = JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false });
        var document = HarnessProfileRegistry.Parse("""
        {"schemaVersion":1,"profiles":[{"id":"business","name":"Business","instructions":"",
          "models":[{"id":"probe","version":"1"}],"defaultModel":"probe","tools":[],
          "maxToolRounds":0,"contextTokens":4096,"outputTokens":256,
          "components":[{"id":"extra","version":"1"}]}]}
        """);
        var registry = new HarnessProfileRegistry().AddModel("probe")
            .AddComponent("extra", "1", "tool", schema, (builder, _, _) => builder.AddTools([profileTool]));
        return new HarnessBuilder()
            .AddModels([new("probe", new Probe())], [new("probe", "probe", "probe")])
            .AddPreset(new("general", "General", "", [], 0))
            .AddProfiles(document, registry)
            .Build(new InMemorySessionStore());
    }

    private static AgentTool Tool(string name) =>
        AgentTool.UtcTime with { Definition = AgentTool.UtcTime.Definition with { Name = name } };

    private sealed class Probe : IModelProvider
    {
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct) =>
            Task.FromResult(new AgentMessage("assistant", "done"));
    }
}

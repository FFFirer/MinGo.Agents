using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;

internal static class ProfileContracts
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static async Task Drain(IAsyncEnumerable<AgentEvent> events) { await foreach (var _ in events) { } }
    private static HarnessProfileDocument Document(string name = "Business", string text = "resource-one", int limit = 4) =>
        HarnessProfileRegistry.Parse("""
        {"schemaVersion":1,"defaultHarness":"business","profiles":[{
          "id":"business","name":"__NAME__","instructions":"PROFILE",
          "models":[{"id":"probe","version":"1"},{"id":"other","version":"1"}],"defaultModel":"probe",
          "tools":[{"id":"effect","version":"1"}],"resources":[{"id":"guide","version":"1"}],
          "maxToolRounds":3,"contextTokens":4096,"outputTokens":256,
          "components":[{"id":"module","version":"1","parameters":{"limit":__LIMIT__}},
            {"id":"first","version":"1","after":["second"]},{"id":"second","version":"1"},
            {"id":"adapter","version":"1"},{"id":"approval","version":"1"},
            {"id":"projection","version":"1"},{"id":"filter","version":"1"},{"id":"observer","version":"1"}]
        }]}
        """.Replace("__NAME__", name).Replace("__LIMIT__", limit.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    public static async Task VerifyAsync()
    {
        var directory = Directory.CreateTempSubdirectory("mingo-profiles-").FullName;
        try
        {
            await InvalidConfigurations();
            foreach (var backend in new[] { "memory", "json", "sqlite" })
            {
                var root = Path.Combine(directory, backend); Directory.CreateDirectory(root);
                var memory = new InMemorySessionStore();
                ISessionStore Store() => backend == "memory" ? memory : backend == "json"
                    ? new FileSessionStore(root) : new SqliteSessionStore(Path.Combine(root, "sessions.db"));
                var fixture = new Fixture(); var runtime = fixture.Build(Store(), Document());
                var session = await runtime.CreateAsync("", null, "business");
                Check(session.ModelId == "probe" && session.ContextLimits is { WindowTokens: 4096, ReservedOutputTokens: 256 } &&
                    session.Plan.Profile!.Resources.Single().Content == "resource-one", "Profile defaults or resources were not snapshotted.");
                await Drain(runtime.RunAsync(session.Id, "profile approval"));
                var run = (await runtime.GetAsync(session.Id))!.Runs.Single();
                Check(run.Status == "waiting_for_human" && fixture.Effects == 0 && fixture.Models == 1 && fixture.Observed > 0,
                    "Profile authorization or observation did not use the existing pipeline.");
                var prompt = fixture.Requests.Single().SystemPrompt!;
                Check(prompt.Contains("resource-one") && prompt.Contains("MODULE-4") && prompt.IndexOf("SECOND", StringComparison.Ordinal) < prompt.IndexOf("FIRST", StringComparison.Ordinal) && prompt.Contains("ADAPTER"),
                    "Module, adapter, middleware order or resource instructions were omitted.");
                Check(!JsonSerializer.Serialize(session.ForPublicView()).Contains("\"limit\""), "Private profile parameters leaked through the public session.");
                var renamed = Document("Renamed");
                renamed = renamed with { DefaultHarness = "general", Profiles = [renamed.Profiles[0] with { DefaultModel = "other" }] };
                runtime = fixture.Build(Store(), renamed);
                await Drain(runtime.DecideAsync(session.Id, run.Id, new(run.ApprovalId!.Value, run.Revision, true)));
                var completed = (await runtime.GetAsync(session.Id))!.Runs.Single();
                Check(completed.Status == "completed" && fixture.Effects == 1 && completed.Output == "[filtered] response" &&
                    fixture.Requests.Last().Messages.Where(message => message.Role == "tool").All(message => message.Text == "[projected]"),
                    "Rename/default changes broke same-run recovery, result projection or text filtering.");
                Check((await runtime.GetAsync(session.Id))!.Plan.Name == "Business", "A new directory label overwrote the session's frozen plan.");
                await runtime.ConfigureContextWindowAsync(session.Id, 2048);
                Check((await runtime.GetAsync(session.Id))!.ContextLimits!.ReservedOutputTokens == 256, "Context defaults escaped the saved output cap.");
                await runtime.ConfigureModelAsync(session.Id, "other", null);
                Check((await runtime.GetAsync(session.Id))!.ContextLimits is { WindowTokens: 4096, ReservedOutputTokens: 256 }, "Model switch discarded the saved profile budget.");
                try { await runtime.ConfigureContextWindowAsync(session.Id, 8192); throw new Exception("Profile context cap was ignored."); } catch (ArgumentException) { }

                var plain = await runtime.CreateAsync("probe", null, "general");
                await Drain(runtime.RunAsync(plain.Id, "unprofiled"));
                Check((await runtime.GetAsync(plain.Id))!.Runs.Single().Output == "SECRET response" && fixture.Effects == 2,
                    "Profile policies leaked into an ordinary preset.");
                var pending = await runtime.CreateAsync("probe", null, "business");
                await Drain(runtime.RunAsync(pending.Id, "must retain old approval"));
                var waiting = (await runtime.GetAsync(pending.Id))!.Runs.Single();
                var before = (fixture.Models, fixture.Effects);
                foreach (var changed in new[] { fixture.Build(Store(), Document(limit: 5)), fixture.Build(Store(), Document(), "resource-two"),
                    fixture.Build(Store(), new HarnessProfileDocument { SchemaVersion = 1 }) })
                {
                    try { await Drain(changed.DecideAsync(pending.Id, waiting.Id, new(waiting.ApprovalId!.Value, waiting.Revision, true))); throw new Exception("Incompatible profile resumed an old approval."); }
                    catch (HarnessProfileCompatibilityException) { }
                    Check((fixture.Models, fixture.Effects) == before && (await changed.GetAsync(pending.Id))!.Runs.Single().Revision == waiting.Revision,
                        "Rejected recovery changed state or dispatched work.");
                }
                runtime = fixture.Build(Store(), Document());
                await Drain(runtime.DecideAsync(pending.Id, waiting.Id, new(waiting.ApprovalId!.Value, waiting.Revision, true)));
                Check(fixture.Effects == before.Effects + 1, "Restoring the original profile could not resume its approval.");
                Check((await runtime.ReadModelCallsAsync(pending.Id)).Length == 2, "Profile execution bypassed the model ledger.");
                var staged = Document() with { Profiles = [Document().Profiles[0] with
                {
                    Components = [], Tools = [], MaxToolRounds = 0,
                    Stages = [new("evidence", "Evidence", "Collect evidence", [], 0),
                        new("brief", "Brief", "Use earlier output", [], 0) { InputsFromStages = ["evidence"] }]
                }] };
                runtime = fixture.Build(Store(), staged);
                var stagedSession = await runtime.CreateAsync("probe", null, "business");
                await Drain(runtime.RunAsync(stagedSession.Id, "staged profile"));
                var stagedRun = (await runtime.GetAsync(stagedSession.Id))!.Runs.Single();
                Check(stagedRun is { Status: "completed", Stages.Count: 2, ModelCalls.Count: 2 } &&
                    stagedRun.ModelCalls.Select(call => call.StageId).SequenceEqual(new[] { "evidence", "brief" }),
                    "Declarative stages did not use the existing stage loop and ledger.");
                var relabeled = staged with { Profiles = [staged.Profiles[0] with { Stages = staged.Profiles[0].Stages
                    .Select(stage => stage with { Name = "Renamed " + stage.Name }).ToArray() }] };
                runtime = fixture.Build(Store(), relabeled);
                await Drain(runtime.RunAsync(stagedSession.Id, "same frozen stages after relabel"));
                Console.WriteLine($"Profiles ({backend}): isolated composition, module/adapter/order, frozen resources, policies, defaults/budgets, rename recovery and incompatible approvals passed.");
            }
            var registry = new HarnessProfileRegistry(); var rootFiles = Path.Combine(directory, "resources"); Directory.CreateDirectory(rootFiles);
            await File.WriteAllTextAsync(Path.Combine(rootFiles, "guide.md"), "file resource");
            registry.LoadResources(new() { SchemaVersion = 1, ResourceFiles = [new("guide", "1", "guide.md")] }, rootFiles);
            try { registry.LoadResources(new() { SchemaVersion = 1, ResourceFiles = [new("escape", "1", "../escape.md")] }, rootFiles); throw new Exception("Resource traversal was accepted."); }
            catch (HarnessProfileException error) { Check(error.Path == "$.resourceFiles[0]", "Resource error lost its location."); }
        }
        finally { Directory.Delete(directory, true); }
    }
    private static Task InvalidConfigurations()
    {
        foreach (var json in new[] { "{\"schemaVersion\":1,\"unknown\":true}", "{\"schemaVersion\":1,\"profiles\":null}", "{\"schemaVersion\":1,\"schemaVersion\":1}",
            "{\"schemaVersion\":1,\"profiles\":[{\"id\":\"x\",\"name\":\"X\",\"components\":[{\"id\":\"module\",\"version\":\"1\",\"unexpected\":2}]}]}" })
        {
            try { HarnessProfileRegistry.Parse(json); throw new Exception("Unknown/duplicate/null JSON was accepted."); }
            catch (HarnessProfileException error) { Check(error.Path.StartsWith('$'), "JSON error lost its path."); }
        }
        var doc = Document(); var profile = doc.Profiles[0]; var first = profile.Components[0];
        var invalid = new[]
        {
            doc with { SchemaVersion = 2 }, doc with { DefaultHarness = "unknown" },
            doc with { Profiles = [profile with { Components = [first with { Version = "unknown" }] }] },
            doc with { Profiles = [profile with { Components = [first with { Id = "unknown" }] }] },
            doc with { Profiles = [profile with { Components = [first with { Parameters = JsonSerializer.SerializeToElement(new { limit = -1 }) }] }] },
            doc with { Profiles = [profile with { Components = [first with { Parameters = JsonSerializer.SerializeToElement(new { extra = 1 }) }] }] },
            doc with { Profiles = [profile with { Components = [new("first", "1") { Before = ["first"] }] }] },
            doc with { Profiles = [profile with { Components = [new("first", "1") { After = ["missing"] }] }] },
            doc with { Profiles = [profile with { Tools = [new("unknown", "1")] }] },
            doc with { Profiles = [profile with { Resources = [new("guide", "bad")] }] },
            doc with { Profiles = [profile with { Models = [new("unknown", "1")] }] },
            doc with { Profiles = [profile with { OutputTokens = 8192 }] },
            doc with { Profiles = [profile with { Stages = [new("stage", "Stage", "", ["not-selected"], 1)] }] }
        };
        foreach (var item in invalid)
        {
            var fixture = new Fixture();
            try { fixture.Build(new InMemorySessionStore(), item); throw new Exception("Invalid profile compiled."); }
            catch (HarnessProfileException error) { Check(error.Path.StartsWith('$') && fixture.Effects == 0 && fixture.Models == 0, "Invalid configuration executed work or lost its location."); }
        }
        return Task.CompletedTask;
    }
    private sealed class Fixture : IModelProvider, IToolAuthorizer, IToolResultProjector, IHarnessObserver
    {
        public int Effects, Models, Observed;
        public List<ModelRequest> Requests { get; } = [];
        public AgentRuntime Build(ISessionStore store, HarnessProfileDocument doc, string resource = "resource-one")
        {
            var empty = JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false });
            var registry = new HarnessProfileRegistry().AddTool("effect").AddModel("probe").AddModel("other").AddResource("guide", "1", resource)
                .AddComponent("module", "1", "module", JsonSerializer.Deserialize<JsonElement>("""{"type":"object","required":["limit"],"additionalProperties":false,"properties":{"limit":{"type":"integer","minimum":0,"maximum":10}}}"""),
                    (builder, descriptor, args) => builder.AddModule(descriptor, new Module(descriptor, args.GetProperty("limit").GetInt32())))
                .AddComponent("first", "1", "model", empty, (builder, descriptor, _) => builder.UseModel(descriptor,
                    (request, delta, next, ct) => next(request with { SystemPrompt = request.SystemPrompt + " FIRST" }, delta, ct)))
                .AddComponent("second", "1", "model", empty, (builder, descriptor, _) => builder.UseModel(descriptor,
                    (request, delta, next, ct) => next(request with { SystemPrompt = request.SystemPrompt + " SECOND" }, delta, ct)))
                .AddComponent("adapter", "1", "adapter", empty, (builder, descriptor, _) => builder.UseModel(descriptor,
                    (request, delta, next, ct) => next(request with { SystemPrompt = request.SystemPrompt + " ADAPTER" }, delta, ct)))
                .AddComponent("approval", "1", "authorizer", empty, (builder, descriptor, _) => builder.AddAuthorizer(descriptor, this))
                .AddComponent("projection", "1", "projector", empty, (builder, descriptor, _) => builder.AddToolResultProjector(descriptor, this))
                .AddComponent("filter", "1", "filter", empty, (builder, descriptor, _) => builder.AddTextFilter(descriptor, new RedactingTextFilter(["SECRET"], "[filtered]")))
                .AddComponent("observer", "1", "observer", empty, (builder, descriptor, _) => builder.AddObserver(descriptor, this));
            return new HarnessBuilder().AddModels([new("probe", (IModelProvider)this)], [new("probe", "probe", "probe"), new("other", "probe", "other")])
                .AddTools([new(new("effect", "effect", empty), (_, _) => { Effects++; return ValueTask.FromResult("SECRET"); })])
                .AddPreset(new("general", "General", "", ["effect"], 3)).AddProfiles(doc, registry).Build(store);
        }
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta, CancellationToken ct)
        {
            Models++; Requests.Add(request);
            if (request.Tools.Count == 0) return Task.FromResult(new AgentMessage("assistant", "stage answer"));
            return Task.FromResult(request.Messages.Any(message => message.Role == "tool")
                ? new AgentMessage("assistant", "SECRET response")
                : new AgentMessage("assistant", "") { Calls = [new("invoke", "effect", "{}")] });
        }
        public ValueTask<ToolAuthorization> AuthorizeAsync(ToolInvocation invocation, CancellationToken ct) => ValueTask.FromResult(ToolAuthorization.RequireApproval);
        public ValueTask<ToolResult> ProjectAsync(ToolInvocation invocation, ToolResult result, CancellationToken ct) => ValueTask.FromResult(result with { Content = "[projected]" });
        public ValueTask ObserveAsync(AgentEvent item, CancellationToken ct) { Observed++; return ValueTask.CompletedTask; }
    }
    private sealed class Module(HarnessComponent descriptor, int limit) : IHarnessModule
    {
        public void Configure(HarnessBuilder builder) => builder.UseModel(new(descriptor.Id + ":model", descriptor.Version),
            (request, delta, next, ct) => next(request with { SystemPrompt = request.SystemPrompt + " MODULE-" + limit }, delta, ct));
    }
}

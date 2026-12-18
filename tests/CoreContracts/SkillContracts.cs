using System.Diagnostics;
using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;
using MinGo.Agents.Hosting;
using MinGo.Agents.Skills;

internal static class SkillContracts
{
    public static async Task VerifyAsync()
    {
        VerifyDiscovery();
        const string marker = "PRIVATE MEETING NOTES INSTRUCTIONS";
        var diagnostics = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == AgentDiagnostics.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity => diagnostics.Enqueue(JsonSerializer.Serialize(new
                { activity.DisplayName, activity.Tags, activity.Events, activity.StatusDescription }))
        };
        ActivitySource.AddActivityListener(listener);
        var definition = new InlineSkill("meeting-notes", "Summarize a meeting.", marker + "\nList decisions and action items.");
        var source = new InlineSkillSource([definition]);
        var router = new ChatRouter();
        var store = new InMemorySessionStore();
        var authorized = true;
        var profile = HarnessProfileRegistry.Parse("""
            {"schemaVersion":1,"profiles":[{"id":"notes","name":"Notes","instructions":"Profile instructions",
            "tools":[],"maxToolRounds":0,"stages":[
              {"id":"outline","name":"Outline","instructions":"Outline the notes","toolNames":[],"maxToolRounds":0},
              {"id":"finish","name":"Finish","instructions":"Finish the notes","toolNames":[],"maxToolRounds":0}
            ]}]}
            """);
        var runtime = new HarnessBuilder()
            .AddModels([new ModelProviderRegistration("probe", (IModelRouteResolver)router)], [new("probe", "probe", "probe")])
            .AddProfiles(profile, new HarnessProfileRegistry())
            .Build(store, new HarnessOptions
            {
                Skills = source,
                AllowSkill = (current, _) => authorized && current.Plan.Profile is not null && current.HarnessId == "notes",
                WorkspaceTools = _ => throw new Exception("Resolved project tools for an unbound session."),
                WorkspaceRules = _ => throw new Exception("Resolved project rules for an unbound session."),
                WorkspaceAvailable = _ => throw new Exception("Resolved a project directory for an unbound session."),
                WorkspaceIdentity = _ => throw new Exception("Resolved project identity for an unbound session.")
            });
        var session = await runtime.CreateAsync("probe", null, "notes");
        Check(session.WorkspaceId is null && session.Plan is { Profile: not null, ToolNames.Count: 0 },
            "The session did not use a workspace-free profile with zero tools.");
        var host = new RunHost(runtime);
        var descriptor = host.ListSkills(session).Single();
        var selection = new SkillSelection(descriptor.Id, descriptor.Digest);
        var changed = new InlineSkillSource([definition with { Text = definition.Text + "\nChanged." }]).List(session).Single();
        Check(descriptor.Id == changed.Id && descriptor.Digest != changed.Digest,
            "A body change must retain the inline skill ID and update the digest.");
        Check(source.Resolve(session, new(descriptor.Id, changed.Digest)) is null, "An incorrect digest resolved to the current body.");

        const string prompt = "Prepare minutes from the notes.";
        var attachment = AgentAttachment.FromBytes("notes.txt", "Agenda"u8.ToArray());
        var input = new RunTurnInput(session.Id, prompt, session.Revision) { Skill = selection, Attachments = [attachment] };
        authorized = false;
        Check(host.ListSkills(session).Count == 0, "A revoked profile still had visible skills.");
        await ExpectFailure(runtime.RunAsync(input), "skill_forbidden");
        authorized = true;
        await ExpectFailure(runtime.RunAsync(input with { Skill = selection with { Digest = changed.Digest } }), "skill_unavailable");
        Check(router.Requests.Count == 0 && (await runtime.GetAsync(session.Id))!.Runs.Count == 0, "Invalid load dispatched work.");
        var events = await ReadAsync(runtime.RunAsync(input));
        Check(events.Last().Type == "done" && router.Requests.Count == 2, "The selected turn did not finish both profile stages.");
        foreach (var request in router.Requests)
        {
            Check(request.Tools.Count == 0, "Selecting a skill changed the tool list.");
            Check(request.SystemPrompt?.Contains("Profile instructions", StringComparison.Ordinal) is true &&
                !request.SystemPrompt.Contains(marker, StringComparison.Ordinal), "Skill text entered the system instructions.");
            var reference = request.Messages.Single(message => message.Text.Contains(marker, StringComparison.Ordinal));
            Check(reference.Role == "user" && reference.Text.Contains("Reference for this turn only", StringComparison.Ordinal) &&
                reference.Text.IndexOf(marker, StringComparison.Ordinal) == reference.Text.LastIndexOf(marker, StringComparison.Ordinal),
                "A stage request did not contain exactly one user-role reference.");
            Check(request.Messages.Single(message => message.Text == prompt).Attachments.Single() == attachment,
                "The original user message or attachment was replaced.");
        }

        var stored = (await store.GetAsync(session.Id, default))!;
        var run = stored.Runs.Single();
        Check(stored.Route?.Protocol == "chat", "The selected turn did not retain the chat route.");
        Check(run.SkillSnapshot?.Text == definition.Text && JsonSerializer.Serialize(run.Skill) == JsonSerializer.Serialize(descriptor),
            "The run omitted the internal snapshot or public descriptor.");
        Check(stored.Messages.First().Text == prompt && !JsonSerializer.Serialize(stored.Messages).Contains(marker, StringComparison.Ordinal),
            "Skill text entered durable conversation history.");
        Check(!JsonSerializer.Serialize(run.ModelCalls).Contains(marker, StringComparison.Ordinal) &&
            !JsonSerializer.Serialize(stored.ForPublicView()).Contains(marker, StringComparison.Ordinal) &&
            !JsonSerializer.Serialize(events).Contains(marker, StringComparison.Ordinal),
            "Skill text entered context diagnostics, the public session, or public events.");

        events = await ReadAsync(runtime.RunAsync(session.Id, "A legacy request with no skill."));
        Check(events.Last().Type == "done" && router.Requests.Count == 4, "The existing RunAsync overload did not finish both stages.");
        Check(router.Requests.Skip(2).All(request => request.Tools.Count == 0 &&
            request.Messages.All(message => !message.Text.Contains(marker, StringComparison.Ordinal))),
            "A later turn retained the previous skill or changed the tools.");
        var next = (await store.GetAsync(session.Id, default))!.Runs.Last();
        Check(next.SkillSnapshot is null && next.Skill is null && !JsonSerializer.Serialize(next.ForPublicView()).Contains("\"Skill", StringComparison.Ordinal),
            "An unselected turn changed the legacy run shape.");
        Console.WriteLine("Skills: stable inline ID, zero-workspace chat route, one copy per stage, next turn isolation and public diagnostic filtering passed.");
        await VerifyBudgetsAsync();
        await VerifyResourcesAsync();
        var root = Directory.CreateTempSubdirectory("mingo-skill-recovery-");
        try
        {
            await VerifyRecoveryAsync("JSON", () => new FileSessionStore(Path.Combine(root.FullName, "sessions")));
            await VerifyRecoveryAsync("SQLite", () => new SqliteSessionStore(Path.Combine(root.FullName, "sessions.db")));
        }
        finally { root.Delete(true); }
        Check(!diagnostics.IsEmpty && diagnostics.All(text => !text.Contains(marker) && !text.Contains(Secret)),
            "Skill content appeared in exported operation diagnostics.");
    }

    private static void VerifyDiscovery()
    {
        var root = Path.Combine(Path.GetTempPath(), "mingo-discovery-" + Guid.NewGuid().ToString("N"));
        try
        {
            void Write(string relative, string name, bool valid = true)
            {
                var dir = Path.Combine(root, relative);
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "SKILL.md"), valid ? $"---\nname: {name}\ndescription: Sample\n---\nBody\n" : "invalid");
            }
            Write("same", "same");
            Write(Path.Combine("same", "same"), "same");
            Write(Path.Combine("group", "same"), "same");
            Write("bad", "bad", false);
            try { Directory.CreateSymbolicLink(Path.Combine(root, "linked"), Path.Combine(root, "same")); }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { }
            var recursive = new SkillDiscovery(root, SkillDiscoveryMode.Recursive).Scan();
            Check(recursive.ErrorCode is null && recursive.Candidates.Select(x => x.RelativePath).SequenceEqual(new[] { "bad", "group/same", "same", "same/same" }), "Recursive discovery ordering or nesting failed.");
            Check(recursive.Candidates[0].File.Document is null && recursive.Candidates.Skip(1).All(x => x.File.Document is not null), "Discovery validation failed.");
            Check(new SkillDiscovery(root, SkillDiscoveryMode.Flat).Scan().Candidates.Count == 2, "Flat discovery changed depth.");
            Check(new SkillDiscovery(Path.Combine(root, "same"), SkillDiscoveryMode.Single).Scan().Candidates.Single().RelativePath == ".", "Single discovery failed.");
            Check(new SkillDiscovery(root, SkillDiscoveryMode.Recursive, maxCandidates: 1).Scan() is { ErrorCode: "skill_catalog_limit", Limit: "candidates", Candidates.Count: 0 }, "Candidate limit published partial results.");
            Check(new SkillDiscovery(root, SkillDiscoveryMode.Recursive, maxEntries: 1).Scan() is { ErrorCode: "skill_catalog_limit", Limit: "entries", Candidates.Count: 0 }, "Entry limit published partial results.");
            Check(new SkillDiscovery(root, SkillDiscoveryMode.Recursive, maxDepth: 1).Scan() is { ErrorCode: "skill_catalog_limit", Limit: "depth", Candidates.Count: 0 }, "Depth limit published partial results.");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static async Task ExpectFailure(IAsyncEnumerable<AgentEvent> source, string code)
    {
        try { await ReadAsync(source); throw new Exception("Unexpected success for " + code); }
        catch (AgentExecutionException error) when (error.Code == code) { }
    }

    private const string Secret = "PRIVATE_REFERENCE_73F405";

    private static async Task VerifyResourcesAsync()
    {
        var source = new Source { Resource = new string('z', 4000) };
        var provider = new ResourceProbe();
        var profile = HarnessProfileRegistry.Parse("""{"schemaVersion":1,"profiles":[{"id":"resources","name":"Resources","allowSkillResources":true,"maxToolRounds":6,"stages":[{"id":"read","name":"Read","instructions":"Read","toolNames":["read_skill_resource"],"maxToolRounds":6}]}]}""");
        var runtime = new HarnessBuilder().AddModels([new ModelProviderRegistration("probe", provider)], [new("probe", "probe", "test")])
            .AddProfiles(profile, new HarnessProfileRegistry()).Build(new InMemorySessionStore(), new HarnessOptions { Skills = source });
        var session = await runtime.CreateAsync("probe", null, "resources");
        var call = new ToolCall("r", "read_skill_resource", "{}");
        var ordinary = new ToolCall("n", "clock", "{}");
        var executions = new[] {
            new ToolExecution(0, call, "projecting") { OriginalResult = new string('a', 4000) },
            new ToolExecution(1, call, "failed") { OriginalResult = new string('b', 4000) },
            new ToolExecution(2, call, "completed") { OriginalResult = new string('c', 4000) },
            new ToolExecution(3, call, "failed") { OriginalResult = "error", OriginalIsError = true },
            new ToolExecution(4, ordinary, "completed") { OriginalResult = "other" }
        };
        var assembly = typeof(HarnessBuilder).Assembly;
        var usageMethod = assembly.GetType("MinGo.Agents.Harness.RunExecution")!.GetMethod("ResourceUsage", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        Check((int)usageMethod.Invoke(null, [executions])! == 12000, "Recovery did not count successful physical resource reads across projection states.");
        var messages = new AgentMessage[] {
            new("assistant", "") { Calls = [ordinary] }, new("tool", "clock result") { Call = ordinary },
            new("assistant", "") { Calls = [call, ordinary] }, new("tool", "private resource") { Call = call }, new("tool", "mixed clock") { Call = ordinary },
            new("assistant", "") { Calls = [ordinary] }, new("tool", "later clock") { Call = ordinary }
        };
        var runForReplay = new AgentRun(Guid.NewGuid(), "probe", "input", DateTimeOffset.UtcNow, "completed", []) { AssistantMessageIndex = 0, ToolMessages = messages };
        var history = new AgentMessage[] { new("assistant", "final") };
        var buildHistory = assembly.GetType("MinGo.Agents.Harness.HarnessContext")!.GetMethod("BuildHistory", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var replay = (IReadOnlyList<AgentMessage>)buildHistory.Invoke(null, [session with { Runs = [runForReplay] }, history, true])!;
        Check(replay.Select(m => m.Text).SequenceEqual(new[] { "", "clock result", "", "later clock", "final" }), "Resource replay filtering lost independent exchanges or retained a mixed batch.");
        var deniedProfile = HarnessProfileRegistry.Parse("""{"schemaVersion":1,"profiles":[{"id":"resources","name":"Resources","maxToolRounds":6}]}""");
        var denied = new HarnessBuilder().AddModels([new ModelProviderRegistration("probe", provider)], [new("probe", "probe", "test")])
            .AddProfiles(deniedProfile, new HarnessProfileRegistry()).Build(new InMemorySessionStore(), new HarnessOptions { Skills = source });
        var deniedSession = await denied.CreateAsync("probe", null, "resources");
        var authorizedProfile = HarnessProfileRegistry.Parse("""{"schemaVersion":1,"profiles":[{"id":"resources","name":"Resources","allowSkillResources":true,"maxToolRounds":6}]}""");
        var authorized = new HarnessBuilder().AddModels([new ModelProviderRegistration("probe", provider)], [new("probe", "probe", "test")])
            .AddProfiles(authorizedProfile, new HarnessProfileRegistry()).Build(new InMemorySessionStore(), new HarnessOptions { Skills = source });
        var authorizedSession = await authorized.CreateAsync("probe", null, "resources");
        Check(authorizedSession.Plan.Profile!.ExecutionId != deniedSession.Plan.Profile!.ExecutionId, "Resource authorization was not bound to profile identity.");
        var events = await ReadAsync(runtime.RunAsync(new RunTurnInput(session.Id, "Read", session.Revision) { Skill = new(source.Item.Id, source.Item.Digest) }));
        var run = (await runtime.GetAsync(session.Id))!.Runs.Single();
        Check(provider.Reads == 6 && run.Tools.Count(t => t.Status == "completed") == 4 && run.Tools.Last().Status == "failed", "Resource cumulative budget failed.");
        Check(!JsonSerializer.Serialize(events).Contains(source.Resource) && !JsonSerializer.Serialize(run.ForPublicView()).Contains(source.Resource), "Resource leaked in public output.");
    }

    private sealed class ResourceProbe : IModelProvider
    {
        public int Reads;
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct)
        {
            Check(request.Tools.Any(t => t.Name == "read_skill_resource"), "Resource tool not authorized.");
            return Task.FromResult(Reads++ < 5 ? new AgentMessage("assistant", "") { Calls = [new(Guid.NewGuid().ToString(), "read_skill_resource", "{\"path\":\"references/a.md\"}")] } : new AgentMessage("assistant", "done"));
        }
    }

    private sealed class Source : ISkillSource
    {
        internal int Loads;
        internal SkillDescriptor Item = new("inline:notes", "notes", "inline", "Notes", "v1");
        internal string Body = Secret;
        internal string Resource = "original resource";
        public IReadOnlyList<SkillDescriptor> List(AgentSession session) => [Item];
        public SkillSnapshot Resolve(AgentSession session, SkillSelection selection)
        {
            Loads++;
            return new(Item, Body) { Resources = [new("references/a.md", Resource, "digest")] }; // Deliberately return the current version even for stale selections.
        }
    }

    private sealed class Probe : IModelProvider
    {
        public bool FailSummary { get; set; }
        public ModelContextLimits ContextLimits => new(2048, 512) { SafetyMarginTokens = 64 };
        internal readonly List<ModelRequest> Requests = [];
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? delta, CancellationToken ct)
        {
            Requests.Add(request);
            if (FailSummary && request.SystemPrompt?.StartsWith("Summarize conversation", StringComparison.Ordinal) == true)
                throw new InvalidOperationException("Failed summary");
            return Task.FromResult(request.Tools.Count > 0 && !request.Messages.Any(m => m.Role == "tool")
                ? new AgentMessage("assistant", "") { Calls = [new("one", "effect", "{}")] } : new AgentMessage("assistant", "OK"));
        }
    }

    private static async Task VerifyBudgetsAsync()
    {
        var provider = new Probe();
        var source = new Source();
        var runtime = AgentRuntime.CreateDirect(new InMemorySessionStore(), [new("probe", provider)], [new("probe", "probe", "test")],
            [], [new("chat", "Chat", "Host", [], 0)], new() { Skills = source });
        var session = await runtime.CreateAsync("probe", null, "chat");
        var host = new RunHost(runtime);
        var input = new RunTurnInput(session.Id, "Notes", session.Revision) { Skill = new(source.Item.Id, source.Item.Digest) };
        source.Item = source.Item with { RequiresWorkspace = true };
        Check(host.ListSkills(session).Single().UnavailableReason == "workspace_required", "Missing workspace was not reported.");
        await ExpectFailure(runtime.RunAsync(input), "skill_capability_missing");
        source.Item = source.Item with { RequiresWorkspace = false, RequiredTools = ["effect"] };
        Check(host.ListSkills(session).Single().UnavailableReason == "tool_required", "Missing tool was not reported.");
        await ExpectFailure(runtime.RunAsync(input), "skill_capability_missing");
        source.Item = source.Item with { RequiredTools = [], Digest = "v2" };
        await ExpectFailure(runtime.RunAsync(input), "skill_unavailable");
        Check(provider.Requests.Count == 0, "Capability or digest mismatch called the model.");
        source.Item = source.Item with { Digest = "v1" };
        await ReadAsync(runtime.RunAsync(session.Id, new string('h', 3200)));
        await ReadAsync(runtime.RunAsync(session.Id, "recent"));
        session = (await runtime.GetAsync(session.Id))!;
        source.Body = Secret + new string('x', 4350);
        var before = provider.Requests.Count;
        var events = await ReadAsync(runtime.RunAsync(input with { ExpectedRevision = session.Revision }));
        session = (await runtime.GetAsync(session.Id))!;
        Check(events.Last() is { Type: "context_limit", Text.Length: > 0 } && session.Runs.Last().FailureCode == "skill_context_limit"
            && session.Runs.Last().ModelCalls.Single().ContextBudget?.InputLimit == 1472 && provider.Requests.Count == before,
            "An oversized reference was truncated, ignored, dispatched, or triggered unnecessary compression.");
        source.Body = Secret + new string('x', 900);
        var id = Guid.NewGuid();
        provider.FailSummary = true;
        Check(host.Submit(id, input with { ExpectedRevision = session.Revision }), "Compression request was not admitted.");
        var failed = await ReadAsync(host.Find(session.Id, id)!.ReadAsync(0, default));
        session = (await runtime.GetAsync(session.Id))!;
        var counts = (provider.Requests.Count, source.Loads);
        Check(failed.Any(item => item.Type == "context_compression_failed") && session.HasTurnExecution(id)
            && session.Runs.All(run => run.TurnExecutionId != id), "Failed summary lost its admission evidence.");
        provider.FailSummary = false;
        host = new RunHost(runtime);
        Check(host.Submit(id, input with { ExpectedRevision = session.Revision }), "Duplicate preflight submit was rejected.");
        await ReadAsync(host.Find(session.Id, id)!.ReadAsync(0, default));
        Check(counts == (provider.Requests.Count, source.Loads), "Retry after a failed preflight reloaded the skill or summary model.");
        events = await ReadAsync(runtime.RunAsync(input with { ExpectedRevision = session.Revision }));
        Check(events.Any(e => e.Type == "context_compression_completed") && events.Last().Type == "done"
            && provider.Requests.Last().Messages.Count(m => m.Text.Contains(Secret)) == 1
            && provider.Requests.Skip(before).SkipLast(1).All(r => r.Messages.All(m => !m.Text.Contains(Secret)))
            && !JsonSerializer.Serialize(events).Contains(Secret), "Compression lost or persisted the private reference.");
        Console.WriteLine("Skills: capability checks, digest mismatch, output reserve, attachment and compression passed.");
    }

    private static async Task VerifyRecoveryAsync(string backend, Func<ISessionStore> open)
    {
        var source = new Source();
        source.Item = source.Item with { RequiresWorkspace = true, RequiredTools = ["effect"] };
        var provider = new Probe();
        var effects = 0;
        var authorized = true;
        var identity = "root-a";
        var tool = new AgentTool(new("effect", "Count", JsonSerializer.SerializeToElement(new { type = "object" })),
            (_, _) => { effects++; return ValueTask.FromResult("counted"); });
        AgentRuntime Build(ISkillSource? catalog, string policy = "one") => AgentRuntime.CreateDirect(open(), [new("probe", provider)],
            [new("probe", "probe", "test")], [tool], [new("review", "Review", "Host", ["effect"], 1)], new()
            {
                Skills = catalog, AllowSkill = (_, _) => authorized, RequiresApproval = _ => true,
                WorkspaceIdentity = _ => identity, WorkspaceRules = _ => new("/private/legacy/AGENTS.md", "Project instructions"),
                WorkspaceAvailable = _ => true, CompositionVersion = policy
            });
        var runtime = Build(source);
        var session = await runtime.CreateAsync("probe", null, "review", Guid.NewGuid());
        var input = new RunTurnInput(session.Id, "Review", session.Revision) { Skill = new(source.Item.Id, source.Item.Digest) };
        var execution = Guid.NewGuid();
        var host = new RunHost(runtime);
        Check(host.Submit(execution, input) && host.Submit(execution, input), "Duplicate execution did not join the stream.");
        var events = await ReadAsync(host.Find(session.Id, execution)!.ReadAsync(0, default));
        var waiting = (await runtime.GetAsync(session.Id))!.Runs.Single();
        Check(waiting.ProjectRuleSource == "/private/legacy/AGENTS.md" && waiting.ForPublicView().ProjectRuleSource == "AGENTS.md" &&
            events.Single(item => item.Type == "project_rules").Text == "AGENTS.md", "Project source path was lost internally or leaked publicly.");
        Check(events.Last().Type == "approval_required" && source.Loads == 1 && provider.Requests.Count == 1 && effects == 0 &&
            !JsonSerializer.Serialize(waiting.ForPublicView()).Contains(Secret), "Initial approval admission was not isolated.");
        var decision = new ApprovalDecision(waiting.ApprovalId!.Value, waiting.Revision, true);
        source.Body = "new version";
        source.Resource = "changed resource";
        source.Item = source.Item with { Digest = "v2" };
        authorized = false;
        await ExpectFailure(Build(source).DecideAsync(session.Id, waiting.Id, decision), "skill_forbidden");
        authorized = true;
        identity = "root-b";
        try { await ReadAsync(Build(source).DecideAsync(session.Id, waiting.Id, decision)); throw new Exception("Workspace change ignored."); }
        catch (ApprovalConflictException) { }
        identity = "root-a";
        try { await ReadAsync(Build(source, "two").DecideAsync(session.Id, waiting.Id, decision)); throw new Exception("Changed policy executed."); }
        catch (InvalidOperationException error) when (error.Message.Contains("composition has changed")) { }
        Check((await runtime.GetAsync(session.Id))!.Runs.Single().Revision == waiting.Revision &&
            effects == 0 && provider.Requests.Count == 1, "Rejected recovery mutated approval or performed work.");
        events = await ReadAsync(Build(source).DecideAsync(session.Id, waiting.Id, decision));
        Check(events.Single(item => item.Type == "project_rules").Text == "AGENTS.md", "Restored rule source exposed a stored path.");
        var paused = (await runtime.GetAsync(session.Id))!.Runs.Single();
        Check(events.Last().Type == "run_paused" && paused.PauseReason == "tool_budget" && effects == 1, "Tool budget pause missing.");
        await ReadAsync(Build(source).DecideAsync(session.Id, waiting.Id, decision));
        runtime = Build(null);
        await ReadAsync(runtime.ContinueAsync(session.Id, paused.Id, paused.Revision));
        var completed = (await runtime.GetAsync(session.Id))!;
        Check(completed.Runs.Single().SkillSnapshot?.Resources is [{ Path: "references/a.md", Text: "original resource" }] &&
            !JsonSerializer.Serialize(completed.ForPublicView()).Contains("original resource", StringComparison.Ordinal),
            "Restart did not preserve the private resource snapshot.");
        Check(completed.Runs.Single() is { Status: "completed", Skill.Digest: "v1" } && provider.Requests.Count == 2 &&
            effects == 1 && source.Loads == 1 && provider.Requests.All(request =>
                request.SystemPrompt!.Contains("Project instructions") && request.Messages.Count(m => m.Text.Contains(Secret)) == 1)
            && !JsonSerializer.Serialize(completed.ForPublicView()).Contains(Secret) &&
            !JsonSerializer.Serialize(await runtime.ReadModelCallsAsync(session.Id)).Contains(Secret),
            "Restart did not retain the private frozen reference or replayed the approved operation.");
        host = new RunHost(Build(source));
        Check(host.Submit(execution, input with { ExpectedRevision = completed.Revision }), "Retry not accepted for deduplication.");
        events = await ReadAsync(host.Find(session.Id, execution)!.ReadAsync(0, default));
        Check(events.Last().Type == "error" && source.Loads == 1 && provider.Requests.Count == 2, "A restart reloaded a duplicate execution.");
        runtime = Build(source);
        await ReadAsync(runtime.RunAsync(input with { ExpectedRevision = completed.Revision, Skill = new(source.Item.Id, "v2") }));
        var cancelled = (await runtime.GetAsync(session.Id))!.Runs.Last();
        await runtime.CancelInteractionAsync(session.Id, cancelled.Id, cancelled.ApprovalId!.Value, cancelled.Revision);
        Check((await runtime.GetAsync(session.Id))!.Runs.Last() is { Status: "cancelled", Continuation: null } && effects == 1,
            "Cancel did not release the approval without side effects.");
        var fresh = await runtime.CreateAsync("probe", null, "review", Guid.NewGuid());
        await ReadAsync(runtime.RunAsync(new RunTurnInput(fresh.Id, "New", fresh.Revision) { Skill = new(source.Item.Id, "v2") }));
        var approval = (await runtime.GetAsync(fresh.Id))!.Runs.Single();
        var (receipt, _) = await runtime.AcceptInteractionAsync(fresh.Id, approval.Id, approval.ApprovalId!.Value,
            new(Guid.NewGuid(), approval.Revision, "approve"));
        var revoked = Build(null);
        authorized = false;
        await ExpectFailure(revoked.ContinueAsync(fresh.Id, approval.Id, receipt.InteractionRevision), "skill_forbidden");
        try { await revoked.CancelPausedSkillAsync(fresh.Id, approval.Id, approval.Revision); throw new Exception("Stale cancel accepted."); }
        catch (ApprovalConflictException) { }
        await revoked.CancelPausedSkillAsync(fresh.Id, approval.Id, receipt.InteractionRevision);
        Check((await revoked.GetAsync(fresh.Id))!.Runs.Single() is { Status: "cancelled", Continuation: null } && effects == 1,
            "Revoked approval was executed or retained on cancellation.");
        authorized = true;
        var budget = await runtime.CreateAsync("probe", null, "review", Guid.NewGuid());
        await ReadAsync(runtime.RunAsync(new RunTurnInput(budget.Id, "Budget", budget.Revision) { Skill = new(source.Item.Id, "v2") }));
        var pending = (await runtime.GetAsync(budget.Id))!.Runs.Single();
        await ReadAsync(runtime.DecideAsync(budget.Id, pending.Id, new(pending.ApprovalId!.Value, pending.Revision, false)));
        var stopped = (await runtime.GetAsync(budget.Id))!.Runs.Single();
        var unknown = stopped with { Tools = [stopped.Tools.Single() with { Status = "unknown" }] };
        var uncertain = await open().CommitAsync(budget with { Id = Guid.NewGuid(), Runs = [unknown] }, null, default);
        try { await runtime.CancelPausedSkillAsync(uncertain.Id, unknown.Id, unknown.Revision); throw new Exception("Unknown effect discarded."); }
        catch (ApprovalConflictException) { }
        Check((await runtime.GetAsync(uncertain.Id))!.Runs.Single().Status == "needs_reconciliation",
            "Cancellation bypassed reconciliation.");
        await runtime.CancelPausedSkillAsync(budget.Id, stopped.Id, stopped.Revision);
        Check((await runtime.GetAsync(budget.Id))!.Runs.Single() is { Status: "cancelled", Continuation: null } && effects == 1,
            "Budget pause cancellation failed.");
        Console.WriteLine($"Skills ({backend}): restart, policy/workspace rejection, frozen approval and budget pause, deduplication and cancellation passed.");
    }

    private static async Task<List<AgentEvent>> ReadAsync(IAsyncEnumerable<AgentEvent> source)
    {
        var events = new List<AgentEvent>();
        await foreach (var item in source) events.Add(item);
        return events;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class ChatRouter : IModelRouteResolver, IModelProvider
    {
        public List<ModelRequest> Requests { get; } = [];

        public (ModelRouteBinding Binding, IModelProvider Provider) BindRoute(string model, ModelRouteBinding? binding,
            bool preferTools, bool requireUnambiguous = false)
        {
            Check(!preferTools && (binding is null || binding.Protocol == "chat"), "The profile selected a tool route.");
            return (binding ?? new("probe", model, "chat", "1"), this);
        }

        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new AgentMessage("assistant", "Some meeting notes."));
        }
    }
}

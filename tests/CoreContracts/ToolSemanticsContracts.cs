using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;

internal static class ToolSemanticsContracts
{
    private static void Check(bool value, string message) { Xunit.Assert.True(value, message); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } Xunit.Assert.Fail($"Expected {typeof(T).Name}."); }

    public static async Task VerifyAsync()
    {
        Check(UserInput.Tool.Semantics.Kind == ToolKind.AskUser && ToolResultReader.Create(() => []).Semantics.Kind == ToolKind.ResultReference,
            "Built-in tool semantics were not declared.");
        Check(AgentTool.UtcTime.Semantics.Kind == ToolKind.Standard, "Standard tool must not declare special semantics.");

        // A custom AskUser tool is driven by metadata only: its delegate differs from UserInput.Tool and its name is arbitrary.
        var ask = new AgentTool(new AgentToolDefinition("ask_custom", "Custom question", Schema()), (_, _) => throw new InvalidOperationException("AskUser delegate must not execute."))
        {
            Semantics = new ToolSemantics
            {
                Kind = ToolKind.AskUser,
                ParseQuestions = args => args.Contains("\"valid\":true", StringComparison.Ordinal) ? new UserInput([new Question("q", "Prompt", "text")]) : null,
                AnswerQuestions = (input, answers) => "custom:" + string.Join(",", answers.Select(answer => answer.Text)),
                InvalidArgumentsResult = "custom invalid arguments"
            }
        };
        Check(!ReferenceEquals(ask.Execute, UserInput.Tool.Execute), "Fixture must differ from the built-in delegate.");
        var tools = new Dictionary<string, AgentTool> { [ask.Definition.Name] = ask };
        var askCall = new ToolCall("call-1", "ask_custom", "{\"valid\":true}");
        var provider = new SequentialProvider(
            new AgentMessage("assistant", "") { Calls = [askCall] },
            new AgentMessage("assistant", "after answer"));
        var loop = new AgentLoop(provider, new("model", "provider", "model"));
        var pausedEvents = new List<AgentLoopEvent>();
        await foreach (var item in loop.RunAsync(new(Guid.NewGuid(), [], tools))) pausedEvents.Add(item);
        Check(pausedEvents.Any(item => item.Type == "interaction_required") &&
            loop.Snapshot.Continuation is { Pending.Count: 1 } continuation &&
            continuation.Pending[0].Call.Id == askCall.Id, "AskUser semantics did not pause the loop.");
        var pending = loop.Snapshot.Continuation!.Pending[0];
        var resumedLoop = new AgentLoop(provider, new("model", "provider", "model"));
        var resumed = new List<AgentLoopEvent>();
        await foreach (var item in resumedLoop.RunAsync(new(Guid.NewGuid(), [], tools), resume: new(loop.Snapshot.Continuation!, null)
            { AnswerOperationId = pending.OperationId, Answers = [new QuestionAnswer("q", null, "hello")] }))
            resumed.Add(item);
        Check(resumed.Any(item => item.Type == "tool" && item.Text == "custom:hello") &&
            resumedLoop.Snapshot.Result?.Reason == AgentLoopEndReason.Completed, "Custom AskUser answers were not resolved through semantics.");

        // End-to-end runtime path persists the questions parsed by the custom tool's semantics.
        var e2eProvider = new SequentialProvider(
            new AgentMessage("assistant", "") { Calls = [new ToolCall("call-e2e", "ask_custom", "{\"valid\":true}")] },
            new AgentMessage("assistant", "e2e complete"));
        var e2eRuntime = new HarnessBuilder()
            .AddModels([new("fake", e2eProvider)], [new("fake", "fake", "model")])
            .AddTools([ask])
            .AddPreset(new("general", "General", "", ["ask_custom"], 2))
            .Build(new InMemorySessionStore());
        var e2eSession = await e2eRuntime.CreateAsync("fake", null, "general");
        var e2eEvents = new List<AgentEvent>();
        await foreach (var item in e2eRuntime.RunAsync(e2eSession.Id, "ask")) e2eEvents.Add(item);
        var pausedRun = (await e2eRuntime.GetAsync(e2eSession.Id))!.Runs.Single();
        var interaction = pausedRun.Interactions.Single();
        Check(e2eEvents.Any(item => item.Type == "interaction_required") &&
            pausedRun.Status == "waiting_for_human" &&
            interaction is { Kind: "question", Question.Questions: [{ Id: "q", Prompt: "Prompt", Type: "text" }] },
            "Runtime did not persist the questions parsed through custom semantics.");
        var (receipt, replayed) = await e2eRuntime.AcceptInteractionAsync(e2eSession.Id, pausedRun.Id, interaction.Id,
            new InteractionSubmission(Guid.NewGuid(), interaction.Revision, "answer",
                [new QuestionAnswer("q", null, "hello")], ExecutionId: Guid.NewGuid()));
        Check(!replayed, "Interaction answer was unexpectedly replayed.");
        await foreach (var _ in e2eRuntime.ContinueAsync(e2eSession.Id, pausedRun.Id, receipt.InteractionRevision)) { }
        var completedRun = (await e2eRuntime.GetAsync(e2eSession.Id))!.Runs.Single();
        Check(completedRun is { Status: "completed", Output: "e2e complete" } &&
            completedRun.Tools.Single().Result == "custom:hello",
            "Resumed runtime did not resolve or persist the custom answer result.");

        // Changing only tool semantics must invalidate a paused run's composition fingerprint.
        var executions = 0;
        AgentTool FingerprintTool(ToolKind kind) => new(new AgentToolDefinition("same_tool", "Same tool", Schema()),
            (_, _) => { executions++; return ValueTask.FromResult("effect"); })
        {
            Semantics = kind == ToolKind.AskUser
                ? new ToolSemantics
                {
                    Kind = ToolKind.AskUser,
                    ParseQuestions = _ => new UserInput([new Question("q", "Prompt", "text")])
                }
                : ToolSemantics.Standard
        };
        var approvalStore = new InMemorySessionStore();
        AgentRuntime ApprovalRuntime(ToolKind kind, IModelProvider modelProvider) => new HarnessBuilder()
            .AddModels([new("fake", modelProvider)], [new("fake", "fake", "model")])
            .AddTools([FingerprintTool(kind)])
            .AddPreset(new("general", "General", "", ["same_tool"], 2))
            .RequireApproval(_ => true)
            .Build(approvalStore);
        var approvalRuntime = ApprovalRuntime(ToolKind.Standard, new SequentialProvider(
            new AgentMessage("assistant", "") { Calls = [new ToolCall("call-same", "same_tool", "{}")] },
            new AgentMessage("assistant", "done")));
        var approvalSession = await approvalRuntime.CreateAsync("fake", null, "general");
        await foreach (var _ in approvalRuntime.RunAsync(approvalSession.Id, "run")) { }
        var approvalWaiting = (await approvalRuntime.GetAsync(approvalSession.Id))!.Runs.Single();
        Check(approvalWaiting is { Status: "waiting_for_human", CompositionHash: not null } && executions == 0,
            "Approval pause did not record a tool fingerprint.");
        var changedRuntime = ApprovalRuntime(ToolKind.AskUser, new SequentialProvider(new AgentMessage("assistant", "done")));
        await Reject<InvalidOperationException>(async () =>
        {
            await foreach (var _ in changedRuntime.DecideAsync(approvalSession.Id, approvalWaiting.Id,
                new(approvalWaiting.ApprovalId!.Value, approvalWaiting.Revision, true))) { }
        });
        Check(executions == 0 && (await changedRuntime.GetAsync(approvalSession.Id))!.Runs.Single().Status == "waiting_for_human",
            "A tool whose kind alone changed resumed an approved operation.");

        // Invalid custom arguments use metadata-provided failure text instead of the built-in message.
        var invalidCall = new ToolCall("call-2", "ask_custom", "{\"valid\":false}");
        var invalidProvider = new SequentialProvider(
            new AgentMessage("assistant", "") { Calls = [invalidCall] },
            new AgentMessage("assistant", "after failure"));
        var invalidLoop = new AgentLoop(invalidProvider, new("model", "provider", "model"));
        var invalidEvents = new List<AgentLoopEvent>();
        await foreach (var item in invalidLoop.RunAsync(new(Guid.NewGuid(), [], tools))) invalidEvents.Add(item);
        Check(invalidEvents.Any(item => item.Type == "tool" && item.Text == "custom invalid arguments") &&
            invalidLoop.Snapshot.Tools.Single().Status == "failed", "AskUser validation used a hardcoded result.");

        // Result-reference tools are reserved by semantics, not only by name.
        var disguised = new AgentTool(new AgentToolDefinition("result_proxy", "Proxy", Schema()), (_, _) => ValueTask.FromResult("x"))
        {
            Semantics = new ToolSemantics { Kind = ToolKind.ResultReference }
        };
        var reservedLoop = new AgentLoop(new SequentialProvider(new AgentMessage("assistant", "text")), new("model", "provider", "model"));
        await Reject<ArgumentException>(async () =>
        {
            await foreach (var _ in reservedLoop.RunAsync(new(Guid.NewGuid(), [], new Dictionary<string, AgentTool> { ["result_proxy"] = disguised }))) { }
        });
        Console.WriteLine("Tool semantics: declared kinds, custom AskUser pause/answer/validation and reserved ResultReference passed.");
    }

    private static JsonElement Schema() => JsonSerializer.SerializeToElement(new { type = "object", properties = new { valid = new { type = "boolean" } } });

    private sealed class SequentialProvider(params AgentMessage[] replies) : IModelProvider
    {
        private int index;
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta, CancellationToken cancellationToken) =>
            Task.FromResult(replies[Math.Min(index++, replies.Length - 1)]);
    }
}

using System.Text.Json;
using MinGo.Agents.Core;

internal static class ToolSemanticsContracts
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new Exception($"Expected {typeof(T).Name}."); }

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

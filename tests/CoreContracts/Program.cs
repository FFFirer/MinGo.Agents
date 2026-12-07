using MinGo.Agents.Core;
using MinGo.Agents.Harness;

var tool = new ToolCall("one", "missing", "{}");
var second = new ToolCall("two", "missing", "[]");
var calls = new AgentMessage("assistant", "") { Calls = [tool, second] };
var text = new AgentMessage("assistant", "done");
await Verify(AgentLoopEndReason.Completed, [text]);
await Verify(AgentLoopEndReason.Completed, [calls, text]);
await Verify(AgentLoopEndReason.ToolRoundLimit, [calls], rounds: 0);
await Verify(AgentLoopEndReason.Failed, []);
await Verify(AgentLoopEndReason.ContextLimit, []);
using var cancelled = new CancellationTokenSource();
cancelled.Cancel();
await Verify(AgentLoopEndReason.Cancelled, [], ct: cancelled.Token);

var approvalCall = new AgentMessage("assistant", "") { Calls = [new("approved", "utc_time", "{}") { ThoughtSignature = "private-signature" }] };
var freshLoop = new AgentLoop();
var checkpoint = new ToolContinuation(0, 0, [], []);
await foreach (var item in freshLoop.RunAsync(Guid.NewGuid(), Guid.NewGuid(),
    new ScriptedProvider([approvalCall]), new("fake", "fake", "fake"), [],
    new Dictionary<string, AgentTool> { ["utc_time"] = AgentTool.UtcTime },
    resume: checkpoint, approved: true, requiresApproval: _ => true))
{
    if (item.Execution?.Call.ThoughtSignature is not null) throw new Exception("Event exposed model signature.");
    if (item.Type == "tool_start") throw new Exception("Stale approval executed a fresh call.");
}
if (freshLoop.Result?.Reason != AgentLoopEndReason.ApprovalRequired)
    throw new Exception("Fresh tool call did not suspend.");

var approvalProvider = new ScriptedProvider([approvalCall, text]);
var store = new FileSessionStore(Path.Combine(Path.GetTempPath(), "mingo-approval-" + Guid.NewGuid()));
AgentRuntime CreateRuntime() => new(store, [new("fake", approvalProvider)], [new("fake", "fake", "fake")],
    harnesses: [new("general", "General", "", ["utc_time"], 2)], requiresApproval: _ => true);
var runtime = CreateRuntime();
var session = await runtime.CreateAsync("fake", null, "general");
var waiting = new List<AgentEvent>();
await foreach (var item in runtime.RunAsync(session.Id, "test")) waiting.Add(item);
var run = (await runtime.GetAsync(session.Id))!.Runs.Single();
if (waiting.Last().Type != "approval_required" || run.ApprovalId is null) throw new Exception("No persisted approval");
runtime = CreateRuntime();
var resumed = new List<AgentEvent>();
await foreach (var item in runtime.DecideAsync(session.Id, run.Id, new(run.ApprovalId.Value, run.Revision, true)))
    resumed.Add(item);
var completed = (await runtime.GetAsync(session.Id))!.Runs.Single();
if (completed.Tools.Count(t => t.Status == "completed") != 1 || resumed.Any(e => e.Execution?.Call.ThoughtSignature is not null)) throw new Exception("Invalid resumed tool history or public event.");
if (completed.Id != run.Id || completed.Status != "completed" || resumed.Last().Type != "done" ||
    approvalProvider.Last!.Messages.Single(m => m.Role == "tool") is not { ToolError: false, Call.Id: "approved" } ||
    approvalProvider.Last.Tools.Count != 1)
    throw new Exception("Approval continuation or successful tool feedback failed");
Console.WriteLine("Persisted approval, same-run resume, successful feedback, tool feedback");

async Task Verify(AgentLoopEndReason expected, AgentMessage[] replies, int rounds = 3,
    CancellationToken ct = default)
{
    var loop = new AgentLoop();
    var provider = new ScriptedProvider(replies) { ContextLimits = expected == AgentLoopEndReason.ContextLimit ? new(2, 1) : null };
    var events = new List<AgentEvent>();
    try
    {
        await foreach (var item in loop.RunAsync(Guid.NewGuid(), Guid.NewGuid(), provider,
            new("fake", "fake", "fake"), [], new Dictionary<string, AgentTool>(), rounds, ct: ct))
            events.Add(item);
    }
    catch (Exception) when (expected != AgentLoopEndReason.Completed) { }
    if (loop.Result?.Reason != expected)
        throw new Exception($"Expected {expected}, got {loop.Result}.");
    if (expected == AgentLoopEndReason.Completed && (loop.Result.Output != "done" || events.Last().Text != "done"))
        throw new Exception("Stream and final output diverged.");
    if (replies.Length == 2 && (provider.Last?.Messages.Count(m => m.Role == "tool" && m.ToolError) != 2 ||
        !loop.Tools.Select(t => t.Call.Id).SequenceEqual(["one", "two"])))
        throw new Exception("Tool errors were not returned in order.");
    Console.WriteLine(expected);
}

sealed class ScriptedProvider(AgentMessage[] replies) : IModelProvider
{
    public ModelContextLimits? ContextLimits { get; init; }
    private int next;
    public ModelRequest? Last { get; private set; }

    public async Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta,
        CancellationToken cancellationToken)
    {
        Last = request;
        if (next == replies.Length) throw new InvalidOperationException("Provider failure");
        var reply = replies[next++];
        if (onDelta is not null && reply.Text.Length > 0) await onDelta(reply.Text);
        return reply;
    }
}

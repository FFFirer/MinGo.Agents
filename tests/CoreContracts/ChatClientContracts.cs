using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;
using MinGo.Agents.Providers.ExtensionsAI;

internal static class ChatClientContracts
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new Exception($"Expected {typeof(T).Name}."); }
    public static async Task VerifyAsync()
    {
        var client = new Fake(); var effects = 0;
        using var adapter = new ChatClientModelProvider(client, "model", new(8192, 512));
        var runtime = new HarnessBuilder().AddModels([new("client", adapter)], [new("client/model", "client", "model")])
            .AddTools([new(new("effect", "One effect", JsonSerializer.SerializeToElement(new { type = "object", properties = new { n = new { type = "integer" } } })),
                (args, ct) => { effects++; Check(args.GetProperty("n").GetInt32() == 3, "Arguments changed."); return ValueTask.FromResult("effect-result"); })])
            .AddPreset(new("plain", "Plain", "", ["effect"], 3)).Build(new InMemorySessionStore());
        var session = await runtime.CreateAsync("client/model", null, "plain");
        var deltas = new List<string>();
        await foreach (var item in runtime.RunAsync(session.Id, "invoke effect")) if (item.Type == "delta") deltas.Add(item.Text!);
        var run = (await runtime.GetAsync(session.Id))!.Runs.Single();
        Check(run.Status == "completed" && effects == 1 && client.Requests.Count == 2 && deltas.Count >= 2 && run.Output == "done", "IChatClient bypassed Core tool loop or lost text deltas.");
        var result = client.Requests[1].SelectMany(message => message.Contents).OfType<FunctionResultContent>().Single();
        Check(result.CallId == "call-1" && Equals(result.Result, "effect-result"), "Tool result lost call correlation.");
        Check(client.Options[0].Tools!.Single() is AIFunctionDeclaration and not AIFunction && client.Options.All(options => options.ConversationId is null),
            "Bridge exposed an invocable tool or reused private server conversation state.");
        Check(run.ModelCalls[0].Usage is { Input: 10, Output: 2 } && run.ModelCalls[1].Usage is { Input: 11, Output: 3 }, "Usage deltas did not aggregate by model call.");
        Check(client.FinallyCount == 2, "Streaming enumerator leaked.");

        client.Mode = "unknown";
        var request = new ModelRequest(Guid.NewGuid(), "system", [new("user", "hi")], []);
        var unknown = await adapter.CompleteAsync(request, null, default);
        Check(unknown.ModelResponse?.Usage is null && unknown.Text == "unknown usage", "Missing usage became zero or private reasoning leaked.");
        var image = AgentAttachment.FromBytes("fixture.png", [137,80,78,71,13,10,26,10]);
        var media = request with { Messages = [new("user", "look") { Attachments = [image] }] };
        var before = client.Requests.Count;
        await Reject<ArgumentException>(() => adapter.CompleteAsync(media, null, default));
        Check(client.Requests.Count == before, "Undeclared image reached borrowed client.");
        using (var visual = new ChatClientModelProvider(client, "model", inputModalities: ["text", "image", "file"]))
        {
            await visual.CompleteAsync(media, null, default);
            Check(client.Requests.Last().SelectMany(message => message.Contents).OfType<DataContent>().Single().MediaType == "image/png", "Image bytes/media type lost.");
            var pdf = AgentAttachment.FromBytes("fixture.pdf", "%PDF-fixture"u8.ToArray());
            await visual.CompleteAsync(request with { Messages = [new("user", "document") { Attachments = [pdf] }] }, null, default);
            Check(client.Requests.Last().SelectMany(message => message.Contents).OfType<DataContent>().Single().Name == "fixture.pdf", "PDF lost file name.");
        }
        Check(!adapter.Capabilities.SupportsReasoningEffort && !adapter.Capabilities.SupportsThoughtSignatureReplay,
            "Bridge must declare its unsupported request features.");
        var signedCall = new ToolCall("signed", "effect", "{}") { ThoughtSignature = "private" };
        var beforeSigned = client.Requests.Count;
        await adapter.CompleteAsync(request with { Messages = [new("assistant", "", signedCall)], ReasoningEffort = "high" }, null, default);
        Check(client.Requests.Count == beforeSigned + 1 &&
            client.Requests.Last().SelectMany(message => message.Contents).OfType<FunctionCallContent>().Single().CallId == "signed" &&
            signedCall.ThoughtSignature == "private", "Unsupported effort or signature did not degrade without mutating caller data.");
        var observations = new List<ModelResponseMetadata>();
        client.Mode = "failure";
        before = client.FinallyCount;
        await Reject<IOException>(() => adapter.CompleteAsync(request with { ObserveResponse = (value, _) => { observations.Add(value); return ValueTask.CompletedTask; } }, null, default));
        Check(observations.Any(item => item.Usage?.Input == 7) && client.FinallyCount == before + 1, "Failure lost partial usage or stream cleanup.");
        client.Mode = "cancel";
        using (var stop = new CancellationTokenSource())
        {
            var pending = adapter.CompleteAsync(request, null, stop.Token);
            await client.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); stop.Cancel();
            await Reject<OperationCanceledException>(() => pending);
        }
        Check(client.Disposed == 0, "Borrowed client was disposed.");
        adapter.Dispose(); Check(client.Disposed == 0, "Wrapper disposed borrowed client.");
        var owned = new Fake(); var owner = new ChatClientModelProvider(owned, "model", ownsClient: true);
        owner.Dispose(); owner.Dispose(); Check(owned.Disposed == 1, "Owned client must be released once.");
        await Reject<ObjectDisposedException>(() => owner.CompleteAsync(request, null, default));
        Console.WriteLine("7C IChatClient: Core text/tool/result loop, IDs, usage/unknown/partial failure, media declaration, private-state degradation, cancellation and borrowed/owned cleanup passed.");
    }
    private sealed class Fake : IChatClient
    {
        public string Mode = "flow"; public int FinallyCount, Disposed;
        public readonly List<ChatMessage[]> Requests = []; public readonly List<ChatOptions> Options = [];
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() => Disposed++;
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var copy = messages.ToArray(); Requests.Add(copy); Options.Add(options!);
            try
            {
                if (Mode == "cancel") { Entered.TrySetResult(); await Task.Delay(Timeout.Infinite, cancellationToken); }
                if (Mode == "failure")
                {
                    yield return new(ChatRole.Assistant, [new UsageContent(new() { InputTokenCount = 7 })]);
                    throw new IOException("Upstream stream failed.");
                }
                if (Mode == "unknown") { yield return new(ChatRole.Assistant, [new TextReasoningContent("PRIVATE-REASONING")]); yield return new(ChatRole.Assistant, "unknown usage"); yield break; }
                var hasResult = copy.SelectMany(message => message.Contents).OfType<FunctionResultContent>().Any();
                yield return new(ChatRole.Assistant, hasResult ? "done" : "hello") { ModelId = "upstream-model", ResponseId = "response-id", ConversationId = "private-conversation" };
                if (!hasResult) yield return new(ChatRole.Assistant, [new FunctionCallContent("call-1", "effect", new Dictionary<string, object?> { ["n"] = 3 })]);
                yield return new(ChatRole.Assistant, [new UsageContent(new() { InputTokenCount = hasResult ? 11 : 10, OutputTokenCount = 1 })]);
                yield return new(ChatRole.Assistant, [new UsageContent(new() { OutputTokenCount = hasResult ? 2 : 1 })])
                { FinishReason = hasResult ? ChatFinishReason.Stop : ChatFinishReason.ToolCalls };
            }
            finally { FinallyCount++; }
        }
    }
}

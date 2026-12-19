using System.Text.Json;
using Microsoft.Extensions.AI;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;
using MinGo.Agents.Providers.ExtensionsAI;

internal static class ExtensionsAIBridgeContracts
{
    private static void Check(bool value, string message) { Xunit.Assert.True(value, message); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        Xunit.Assert.Fail($"Expected {typeof(T).Name}.");
    }

    public static async Task VerifyAsync()
    {
        await ToolAdaptersAsync();
        await ProviderChatClientAsync();
        Console.WriteLine("7D ExtensionsAI bridge: AgentTool<->AIFunction and IModelProvider->IChatClient streaming, tool history, usage, cancellation and error paths passed.");
    }

    private static async Task ToolAdaptersAsync()
    {
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { n = new { type = "integer" } },
            required = new[] { "n" },
            additionalProperties = false
        });
        var calls = 0;
        var source = new AgentTool(new("double", "Double a number", schema), (arguments, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            calls++;
            Check(arguments.ValueKind == JsonValueKind.Object && arguments.GetProperty("n").GetInt32() == 4,
                "AgentTool arguments did not round-trip through AIFunction.");
            return ValueTask.FromResult("eight");
        });
        var function = source.ToAIFunction();
        Check(function.Name == "double" && function.Description == "Double a number" &&
            JsonElement.DeepEquals(function.JsonSchema, schema), "AgentTool -> AIFunction metadata was not preserved.");
        var invoked = await function.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["n"] = JsonSerializer.SerializeToElement(4)
        }));
        Check(invoked is "eight" && calls == 1, "AgentTool -> AIFunction did not execute or returned a wrong result.");

        var empty = new AgentTool(new("ping", "No arguments", JsonSerializer.SerializeToElement(new { type = "object" })),
            (arguments, _) =>
            {
                Check(arguments.ValueKind == JsonValueKind.Object && !arguments.EnumerateObject().Any(),
                    "Empty AIFunction arguments did not become an empty JSON object.");
                return ValueTask.FromResult("pong");
            });
        Check(await empty.ToAIFunction().InvokeAsync(new AIFunctionArguments()) is "pong",
            "AgentTool -> AIFunction failed without arguments.");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var blocking = new AgentTool(new("cancel", "Cancel", schema),
            (_, token) => { token.ThrowIfCancellationRequested(); return ValueTask.FromResult("never"); });
        await Reject<OperationCanceledException>(() => blocking.ToAIFunction()
            .InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["n"] = 1 }), cancelled.Token).AsTask());

        var declaration = source.ToAIFunctionDeclaration();
        Check(declaration is AIFunctionDeclaration and not AIFunction && declaration.Name == "double" &&
            declaration.Description == "Double a number" && JsonElement.DeepEquals(declaration.JsonSchema, schema),
            "Declaration-only tool exposed an executable function or lost metadata.");

        var aiCalls = 0;
        var aiFunction = AIFunctionFactory.Create((int n, CancellationToken ct) =>
        {
            ct.ThrowIfCancellationRequested();
            aiCalls++;
            return $"calc:{n}";
        }, "calc", "Calculate a value");
        var converted = aiFunction.ToAgentTool();
        Check(converted.Revision == "1" && converted.Semantics.Kind == ToolKind.Standard &&
            converted.Definition.Name == "calc" && converted.Definition.Description == "Calculate a value" &&
            JsonElement.DeepEquals(converted.Definition.Parameters, aiFunction.JsonSchema),
            "AIFunction -> AgentTool lost metadata or defaults.");
        var arguments = JsonSerializer.SerializeToElement(new { n = 5 });
        Check(await converted.Execute(arguments, default) == "calc:5" && aiCalls == 1,
            "AIFunction -> AgentTool did not execute the wrapped function.");
        await Reject<ArgumentException>(() => converted.Execute(JsonSerializer.SerializeToElement(new[] { 1 }), default).AsTask());
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Reject<OperationCanceledException>(() => converted.Execute(arguments, stop.Token).AsTask());

        var provider = new ScriptedBridgeProvider(
            new AgentMessage("assistant", "") { Calls = [new("call-1", "calc", "{\"n\":7}")] },
            new AgentMessage("assistant", "done"));
        var runtime = new HarnessBuilder()
            .AddModels([new("fake", provider)], [new("fake", "fake", "fake")])
            .AddTools([converted])
            .AddPreset(new("general", "General", "", ["calc"], 2))
            .Build(new InMemorySessionStore());
        var session = await runtime.CreateAsync("fake", null, "general");
        await foreach (var _ in runtime.RunAsync(session.Id, "use calc")) { }
        var run = (await runtime.GetAsync(session.Id))!.Runs.Single();
        var toolMessage = provider.Requests.Last().Messages.Last(message => message.Role == "tool");
        Check(run.Status == "completed" && aiCalls == 2 && run.Tools.Single().Result == "calc:7" &&
            toolMessage.Call?.Id == "call-1" && toolMessage.Text == "calc:7",
            "AIFunction wrapper did not execute through the MinGo loop.");
    }

    private static async Task ProviderChatClientAsync()
    {
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { n = new { type = "integer" } },
            required = new[] { "n" }
        });
        var provider = new BridgeProvider();
        var client = new ModelProviderChatClient(provider, "default-model", "MinGo.Test");
        var declaration = new AgentTool(new("effect", "Effect", schema), (_, _) => ValueTask.FromResult("unused")).ToAIFunctionDeclaration();
        var messages = new[]
        {
            new ChatMessage(ChatRole.System, "system rules"),
            new ChatMessage(ChatRole.User, "hello")
        };
        var options = new ChatOptions
        {
            Instructions = "agent instructions",
            ModelId = "default-model",
            MaxOutputTokens = 256,
            Tools = [declaration],
            Reasoning = new() { Effort = ReasoningEffort.High }
        };
        var response = await client.GetResponseAsync(messages, options);
        Check(response.Text == "hello" && response.ModelId == "response-model" && response.ResponseId == "response-id" &&
            response.FinishReason == ChatFinishReason.ToolCalls &&
            response.Usage is { InputTokenCount: 10, OutputTokenCount: 2, CachedInputTokenCount: 4, ReasoningTokenCount: 1 },
            "IChatClient adapter lost response text, model, response ID, finish reason or usage.");
        var call = response.Messages.Single().Contents.OfType<FunctionCallContent>().Single();
        Check(call.CallId == "call-1" && call.Name == "effect" &&
            call.Arguments?["n"] is JsonElement value && value.GetInt32() == 3,
            "IChatClient adapter lost function call ID, name or arguments.");
        var request = provider.Requests.Single();
        Check(request.SystemPrompt == "agent instructions\n\nsystem rules" &&
            request.Messages.Single(message => message.Role == "user").Text == "hello" &&
            request.Tools.Single().Name == "effect" && request.Tools.Single().Description == "Effect" &&
            JsonElement.DeepEquals(request.Tools.Single().Parameters, schema) &&
            request.MaxOutputTokens == 256 && request.ReasoningEffort == "high",
            "IChatClient adapter lost instructions, system prompt, tools, budget or reasoning effort.");
        Check(request.Messages.All(message => message.Role != "system"), "System message leaked into MinGo message list.");

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(messages, options)) updates.Add(update);
        Check(updates.Take(2).Select(update => update.Contents.OfType<TextContent>().Single().Text)
                .SequenceEqual(["hel", "lo"]) &&
            updates.Take(2).All(update => update.ModelId == "default-model") &&
            updates.Last().FinishReason == ChatFinishReason.ToolCalls,
            "Streaming adapter did not yield live text increments or finish reason.");
        var aggregated = updates.ToChatResponse();
        Check(aggregated.Text == "hello" && aggregated.FinishReason == ChatFinishReason.ToolCalls &&
            aggregated.ModelId == "response-model" && aggregated.ResponseId == "response-id" &&
            aggregated.Usage is { InputTokenCount: 10, OutputTokenCount: 2, CachedInputTokenCount: 4, ReasoningTokenCount: 1 } &&
            aggregated.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>()
                .Single() is { CallId: "call-1", Name: "effect" },
            "Streaming aggregation lost text, function call, usage or metadata.");

        var buffered = new BridgeProvider { Mode = "buffered" };
        var bufferedUpdates = new List<ChatResponseUpdate>();
        await foreach (var update in new ModelProviderChatClient(buffered).GetStreamingResponseAsync(messages))
            bufferedUpdates.Add(update);
        var bufferedResponse = bufferedUpdates.ToChatResponse();
        Check(bufferedResponse.Text == "buffered" && bufferedResponse.FinishReason == ChatFinishReason.Stop &&
            bufferedResponse.Usage is null, "Buffered provider response was dropped or invented usage.");

        var cancelProvider = new BridgeProvider { Mode = "cancel" };
        var cancelClient = new ModelProviderChatClient(cancelProvider);
        using var stop = new CancellationTokenSource();
        await using (var enumerator = cancelClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")], null, stop.Token)
            .GetAsyncEnumerator())
        {
            Check(await enumerator.MoveNextAsync() &&
                enumerator.Current.Contents.OfType<TextContent>().Single().Text == "partial",
                "Streaming adapter did not yield before cancellation.");
            stop.Cancel();
            await Reject<OperationCanceledException>(async () => { await enumerator.MoveNextAsync(); });
        }

        var historyProvider = new BridgeProvider { Mode = "plain" };
        var historyClient = new ModelProviderChatClient(historyProvider);
        await historyClient.GetResponseAsync(
        [
            new ChatMessage(ChatRole.Assistant,
            [
                new TextContent("calling"),
                new FunctionCallContent("call-1", "effect", new Dictionary<string, object?> { ["n"] = 3 })
            ]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", "effect-result")]),
            new ChatMessage(ChatRole.User, [new TextContent("continue")])
        ]);
        var mapped = historyProvider.Requests.Single().Messages;
        Check(mapped.Count == 3 && mapped[0] is { Role: "assistant", Text: "calling" } &&
            mapped[0].ToolCalls.Single() is { Id: "call-1", Name: "effect", Arguments: "{\"n\":3}" } &&
            mapped[1] is { Role: "tool", Text: "effect-result", ToolError: false } &&
            mapped[1].Call is { Id: "call-1", Name: "effect" } &&
            mapped[2] is { Role: "user", Text: "continue" },
            "Tool call/result history did not map into MinGo messages.");
        await historyClient.GetResponseAsync(
        [
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", "effect", new Dictionary<string, object?> { ["n"] = 3 })]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", "failed") { Exception = new InvalidOperationException("boom") }])
        ]);
        Check(historyProvider.Requests.Last().Messages[1] is { Role: "tool", ToolError: true, Text: "failed" },
            "Tool error flag or result text was lost.");
        await historyClient.GetResponseAsync(
        [
            new ChatMessage(ChatRole.User,
            [
                new TextContent("see"),
                new DataContent(new byte[] { 1, 2, 3 }, "application/octet-stream") { Name = "file.bin" }
            ])
        ]);
        Check(historyProvider.Requests.Last().Messages.Single().Attachments.Single() is
            { Name: "file.bin", MediaType: "application/octet-stream", Data: "AQID" },
            "DataContent did not map to a MinGo attachment.");

        provider = new BridgeProvider();
        client = new ModelProviderChatClient(provider);
        var invocations = 0;
        var invocable = new AgentTool(new("calc", "Calculate", schema), (_, _) =>
        {
            invocations++;
            return ValueTask.FromResult("unexpected");
        }).ToAIFunction();
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions { Tools = [invocable] });
        Check(invocations == 0 && provider.Requests.Last().Tools.Single().Name == "calc",
            "Bridge invoked a function or failed to forward its declaration.");
        await Reject<NotSupportedException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")], new ChatOptions { Tools = [new UnsupportedTool()] }));
        await Reject<ArgumentException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")], new ChatOptions { Tools = [declaration, declaration] }));
        await Reject<ArgumentException>(() => client.GetResponseAsync([new ChatMessage(ChatRole.Tool, "orphan")]));
        await Reject<NotSupportedException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, [new AIContent()])]));

        var unknown = await new ModelProviderChatClient(new BridgeProvider { Mode = "unknown" })
            .GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        Check(unknown.Text == "plain" && unknown.Usage is null && unknown.FinishReason == ChatFinishReason.Stop &&
            unknown.ModelId is null, "Unknown usage or default metadata was invented.");
        var metadata = (ChatClientMetadata?)client.GetService(typeof(ChatClientMetadata));
        Check(metadata is { ProviderName: "MinGo.Agents", DefaultModelId: null } &&
            ReferenceEquals(client.GetService(typeof(IChatClient)), client) && client.GetService(typeof(string)) is null,
            "ChatClientMetadata or service resolution was lost.");
        var namedMetadata = (ChatClientMetadata?)new ModelProviderChatClient(provider, "default-model", "MinGo.Test")
            .GetService(typeof(ChatClientMetadata));
        Check(namedMetadata is { ProviderName: "MinGo.Test", DefaultModelId: "default-model" },
            "Constructor metadata was not exposed.");

        // Fixed-model adapter: mismatched explicit model selection is rejected before provider invocation.
        var boundClient = new ModelProviderChatClient(provider, "default-model", "MinGo.Test");
        var mismatchBefore = provider.Requests.Count;
        await Reject<NotSupportedException>(() => boundClient.GetResponseAsync(messages,
            new ChatOptions { ModelId = "different-model" }));
        await Reject<NotSupportedException>(async () =>
        {
            await foreach (var _ in boundClient.GetStreamingResponseAsync(messages,
                new ChatOptions { ModelId = "different-model" })) { }
        });
        Check(provider.Requests.Count == mismatchBefore, "Mismatched model selection invoked the provider.");

        // Unbound adapter never reports a requested ChatOptions.ModelId as the actual model.
        var requested = new ChatOptions { ModelId = "requested-model" };
        var unboundResponse = await new ModelProviderChatClient(new BridgeProvider { Mode = "plain" })
            .GetResponseAsync(messages, requested);
        Check(unboundResponse.ModelId is null, "Unbound adapter reported the requested model as the actual model.");
        var unboundUpdates = new List<ChatResponseUpdate>();
        await foreach (var update in new ModelProviderChatClient(new BridgeProvider { Mode = "plain" })
            .GetStreamingResponseAsync(messages, requested)) unboundUpdates.Add(update);
        Check(unboundUpdates.All(update => update.ModelId is null),
            "Unbound streaming adapter reported the requested model as the actual model.");

        var actualResponse = await new ModelProviderChatClient(new BridgeProvider())
            .GetResponseAsync(messages, requested);
        Check(actualResponse.ModelId == "response-model", "Actual response model did not win over the requested model.");

        var fallbackResponse = await new ModelProviderChatClient(new BridgeProvider { Mode = "plain" }, "default-model")
            .GetResponseAsync(messages);
        var fallbackUpdates = new List<ChatResponseUpdate>();
        await foreach (var update in new ModelProviderChatClient(new BridgeProvider { Mode = "plain" }, "default-model")
            .GetStreamingResponseAsync(messages)) fallbackUpdates.Add(update);
        Check(fallbackResponse.ModelId == "default-model" &&
            fallbackUpdates.All(update => update.ModelId == "default-model"),
            "Bound model was not used as the response ModelId fallback.");
    }

    private sealed class ScriptedBridgeProvider(params AgentMessage[] responses) : IModelProvider
    {
        private int index;
        public List<ModelRequest> Requests { get; } = [];
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(responses[Math.Min(index++, responses.Length - 1)]);
        }
    }

    private sealed class BridgeProvider : IModelProvider
    {
        public string Mode { get; init; } = "tools";
        public List<ModelRequest> Requests { get; } = [];
        public async Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta, CancellationToken ct)
        {
            Requests.Add(request);
            if (Mode == "cancel")
            {
                if (onDelta is not null) await onDelta("partial");
                await Task.Delay(Timeout.Infinite, ct);
            }
            if (Mode == "buffered") return new AgentMessage("assistant", "buffered");
            if (Mode == "unknown") return new AgentMessage("assistant", "plain");
            if (Mode == "plain") return new AgentMessage("assistant", "plain");
            if (onDelta is not null)
            {
                await onDelta("hel");
                await onDelta("lo");
            }
            return new AgentMessage("assistant", "hello")
            {
                Calls = [new("call-1", "effect", "{\"n\":3}")],
                ModelResponse = new(new ModelUsage(10, 2, 4, null, 1), "response-model", "response-id", "tool_calls", 12.5)
            };
        }
    }

    private sealed class UnsupportedTool : AITool
    {
    }
}

using System.Net;
using System.Text;
using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Providers;

internal static class ProviderExpansionContracts
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new Exception($"Expected {typeof(T).Name}."); }
    public static async Task DashScopeAsync()
    {
        var supplier = new DashScopeSupplier();
        var suppliers = new SupplierRegistry(ProviderDirectory.DefaultAdapters());
        var setting = new ProviderSetting("qwen", "dashscope", "https://proxy.test/prefix/compatible-mode/v1", []);
        var pages = new List<string>();
        var fail = false;
        using var http = new HttpClient(new Handler(async request =>
        {
            pages.Add(request.RequestUri!.AbsoluteUri);
            Check(request.Headers.Authorization?.Parameter == "fixture-key", "Missing inventory authentication.");
            var page = request.RequestUri.Query.Contains("page_no=1") ? 1 : 2;
            if (page == 2 && fail) return new(HttpStatusCode.BadGateway);
            return Json(new { success = true, output = new { total = 3, page_no = page, models = page == 1
                ? new object[] { new { model = "qwen3-32b", model_info = new { context_window = 32768, max_input_tokens = 30000, reasoning_max_input_tokens = 16000, max_output_tokens = 4096, reasoning_max_output_tokens = 2048 } }, new { model = "duplicate" } }
                : new object[] { new { model = "duplicate" } } } });
        }));
        ValueTask Auth(HttpRequestMessage request, CancellationToken _) { request.Headers.Authorization = new("Bearer", "fixture-key"); return ValueTask.CompletedTask; }
        var models = await supplier.DiscoverAsync(setting, http, Auth, default);
        Check(models.Length == 2 && pages.Count == 2 && pages.All(path => path.StartsWith("https://proxy.test/prefix/api/v1/models?")), "Pagination lost prefix or deduplication.");
        Check(models.Single(model => model.Id == "qwen3-32b").Protocols!.Single() is { MaxInputTokens: 16000, MaxOutputTokens: 2048 }, "Thinking limits were not conservatively enforced.");
        fail = true; await Reject<HttpRequestException>(() => supplier.DiscoverAsync(setting, http, Auth, default));
        using (var stop = new CancellationTokenSource())
        {
            stop.Cancel();
            await Reject<OperationCanceledException>(() => supplier.DiscoverAsync(setting, http, Auth, stop.Token));
        }
        using (var incomplete = new HttpClient(new Handler(_ => Task.FromResult(Json(new { success = true, output = new { total = 1, page_no = 1, models = Array.Empty<object>() } })))))
            await Reject<JsonException>(() => supplier.DiscoverAsync(setting, incomplete, Auth, default));
        foreach (var region in new[] { "dashscope", "dashscope-intl", "dashscope-us", "dashscope-hk" })
        {
            var adapter = suppliers.Get(region);
            Check(adapter.Inference(setting with { Endpoint = null }, "chat", "qwen3-32b").AbsolutePath == "/compatible-mode/v1/chat/completions", "Regional endpoint mismatch.");
        }
        var bodies = new List<JsonElement>();
        using var inference = new HttpClient(new Handler(async request =>
        {
            bodies.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone());
            return new(HttpStatusCode.OK) { Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        }));
        var configured = setting with { Models = [new("qwen3-32b", "chat", [new("chat") { ReasoningEfforts = ["none", "high"] }])] };
        await Reject<ArgumentException>(() => Task.FromResult(ProviderDirectory.Create(suppliers, setting with { Models = [new("qwen3-32b", "messages", [new("messages")])] }, inference, () => null)));
        var client = ProviderDirectory.Create(suppliers, configured, inference, () => null);
        var bound = client.SelectRoute("qwen3-32b", null, false).Provider;
        foreach (var effort in new[] { "none", "high" })
            await bound.CompleteAsync(new(Guid.NewGuid(), null, [new("user", "hello")], []) { ReasoningEffort = effort }, null, default);
        Check(!bodies[0].GetProperty("enable_thinking").GetBoolean() && bodies[1].GetProperty("enable_thinking").GetBoolean() &&
            bodies.All(body => !body.TryGetProperty("reasoning_effort", out _)), "DashScope thinking must be top-level enable_thinking.");
        var generic = ProviderDirectory.Create(suppliers, configured with { Kind = "compatible" }, inference, () => null);
        await generic.SelectRoute("qwen3-32b", null, false).Provider.CompleteAsync(new(Guid.NewGuid(), null, [new("user", "hi")], []) { ReasoningEffort = "high" }, null, default);
        Check(bodies.Last().GetProperty("reasoning_effort").GetString() == "high" && !bodies.Last().TryGetProperty("enable_thinking", out _), "Generic gateway inherited DashScope inference semantics.");
        var effortClient = ProviderDirectory.Create(suppliers, setting with { Models = [new("qwen3.8-max", "chat")] }, inference, () => null)
            .SelectRoute("qwen3.8-max", null, false).Provider;
        await effortClient.CompleteAsync(new(Guid.NewGuid(), null, [new("user", "hi")], []) { ReasoningEffort = "medium" }, null, default);
        Check(bodies.Last().GetProperty("enable_thinking").GetBoolean() && bodies.Last().GetProperty("reasoning_effort").GetString() == "medium", "Effort-capable Qwen lost its explicit level.");
        await effortClient.CompleteAsync(new(Guid.NewGuid(), null, [new("user", "hi")], []) { ReasoningEffort = "none" }, null, default);
        Check(!bodies.Last().GetProperty("enable_thinking").GetBoolean() && !bodies.Last().TryGetProperty("reasoning_effort", out _), "Disabled thinking retained an incompatible effort.");
        using (var emptyReasoning = new HttpClient(new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"\",\"tool_calls\":[{\"index\":0,\"id\":\"empty\",\"function\":{\"name\":\"tool\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n") }))))
        {
            var response = await ProviderDirectory.Create(suppliers, configured, emptyReasoning, () => null).SelectRoute("qwen3-32b", null, true).Provider
                .CompleteAsync(new(Guid.NewGuid(), null, [new("user", "hi")], []), null, default);
            Check(response.Call?.ThoughtSignature == "", "Empty private continuation was confused with absent continuation.");
        }
        Console.WriteLine("7A DashScope: paged authenticated inventory, deduplication, failure, proxy prefix, regions and actual thinking wire encoding passed.");
    }
    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    public static async Task CatalogAsync()
    {
        var provider = new ProviderSetting("native", "openai", null, []);
        var model = new ModelSetting("gpt-4.1", "chat", [new("chat")]);
        var catalog = ModelCapacityCatalog.Default;
        var suppliers = new SupplierRegistry(ProviderDirectory.DefaultAdapters());
        ModelSetting Apply(ModelCapacityCatalog source, ProviderSetting target, ModelSetting value) => source.Apply(suppliers.Find(target.Kind), target, value);
        var filled = Apply(catalog, provider, model).Protocols!.Single();
        Check(filled.ContextWindow == 1047576 && filled.MaxOutputTokens == 32768 && filled.MaxInputTokens is null &&
            filled.CatalogFields!.Contains("context_window") && filled.CapacitySource!.Contains("openai.com") && filled.CapacityCheckedOn == "2026-12-10", "Missing reviewed capacity provenance.");
        var upstream = Apply(catalog, provider, model with { Protocols = [new("chat", ContextWindow: 8192, MaxOutputTokens: 2048)] }).Protocols!.Single();
        Check(upstream.ContextWindow == 8192 && upstream.MaxOutputTokens == 2048 && upstream.CatalogFields!.Length == 0, "Catalog overwrote upstream capacities.");
        var partial = Apply(catalog, provider, model with { Protocols = [new("chat", ContextWindow: 8192)] }).Protocols!.Single();
        Check(partial.ContextWindow == 8192 && partial.MaxOutputTokens == 32768 && partial.CatalogFields!.SequenceEqual(["max_output_tokens"]), "Partial provider metadata lost field provenance.");
        foreach (var unknown in new[] { model with { Id = "GPT-4.1" }, model with { Id = "gpt-4.1-unlisted" }, model with { Protocols = [new("messages")] } })
            Check(Apply(catalog, provider, unknown).Protocols!.Single().ContextWindow is null, "Catalog guessed an unknown identity.");
        Check(Apply(catalog, provider with { Kind = "compatible" }, model).Protocols!.Single().ContextWindow is null, "Same-name gateway inherited native limits.");
        var manual = Apply(catalog, provider, model with { ContextWindowOverride = 4096 }).Protocols!.Single();
        Check(manual.ContextWindow is null && manual.MaxOutputTokens == 32768, "Catalog overrode explicit manual window.");
        var updated = new ModelCapacityCatalog([new("openai", "gpt-4.1", "chat", 2000000, null, 65536, "https://example.test/reviewed", new(2026, 12, 10))]);
        Check(Apply(updated, provider, model with { Protocols = [filled] }).Protocols!.Single().ContextWindow == 2000000, "Reviewed snapshot could not refresh its own fields.");
        var unknownProvider = provider with { Kind = "dashscope", Endpoint = "https://gateway.test/compatible-mode/v1" };
        Check(Apply(catalog, unknownProvider, model with { Id = "qwen3.5-plus-2026-02-15" }).Protocols!.Single().ContextWindow is null, "Proxy received unverified native capacity.");
        // Catalog refresh changes model capability, never the user's persisted budget.
        using var http = new HttpClient(new Handler(_ => Task.FromResult(Json(new { }))));
        var route = ProviderDirectory.Create(suppliers, provider with { Models = [model] }, http, () => null);
        var runtime = new MinGo.Agents.Harness.HarnessBuilder().AddModels([new("native", route)], [new("native/gpt-4.1", "native", "gpt-4.1")])
            .AddTools([]).AddPreset(new("plain", "Plain", "", [], 1)).Build(new MinGo.Agents.Harness.InMemorySessionStore());
        var session = await runtime.CreateAsync("native/gpt-4.1", null, "plain");
        await runtime.ConfigureContextAsync(session.Id, new(4096, 512));
        runtime.SetModelCatalog(new([new("native", route)], [new("native/gpt-4.1", "native", "gpt-4.1") { ContextWindow = 2000000 }]));
        Check((await runtime.GetAsync(session.Id))!.ContextLimits!.WindowTokens == 4096, "Capability refresh expanded saved session budget.");
        Console.WriteLine("7B capacity catalog: exact identity, unknown/gateway isolation, per-field upstream precedence, source/date, reviewed refresh and saved budget preservation passed.");
    }
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => handle(request); }
}

using System.Net;
using System.Text;
using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Providers;

internal static class SupplierContracts
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static void Reject<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        catch (Exception error) { throw new Exception($"{message}: expected {typeof(T).Name}, got {error.GetType().Name}."); }
        throw new Exception($"{message}: expected {typeof(T).Name}.");
    }

    public static async Task VerifyAsync()
    {
        // Built-in adapters declare the provider-specific rules the generic factory no longer tests by type or ID.
        Check(new DeepSeekSupplier() is { DeepSeekThinking: true, AcceptsNoneReasoningEffort: true, IncludeChatUsage: true }, "DeepSeek capability declaration");
        Check(new DashScopeSupplier() is { PreserveChatReasoning: true, ValidatesExplicitEndpoint: true, RestrictsEndpointQuery: true, AllowsCustomEndpoints: true, IncludeChatUsage: true }, "DashScope capability declaration");
        Check(new CompatibleSupplier() is { RequiresEndpoint: true, AllowsCustomEndpoints: true }, "Compatible capability declaration");
        Check(new OpenCodeZenSupplier().IsValidModelId("gpt-5.6") && new OpenCodeGoSupplier().IsValidModelId("model.v1-x") &&
            !new OpenCodeZenSupplier().IsValidModelId("bad id"), "OpenCode model ID declaration");
        Check(new OpenAiSupplier().DocumentedEfforts("gpt-5", "chat")?.Contains("minimal") == true &&
            new OpenAiSupplier().DocumentedEfforts("gpt-5.3-codex-2026-01-01", "chat")?.Contains("xhigh") == true, "OpenAI documented efforts declaration");
        Check(new DashScopeSupplier().DocumentedEfforts("qwen3-32b", "chat") is ["none", "high"], "DashScope documented efforts declaration");

        // Provider-specific validation stays on the adapters with unchanged messages.
        Reject<ArgumentException>(() => new DashScopeSupplier().ValidateProvider(new ProviderSetting("x", "dashscope", null,
            [new("m", "messages", [new ModelProtocol("messages")])])), "DashScope chat-only guard");
        Reject<ArgumentException>(() => new DashScopeSupplier().ValidateSettings(new ProviderSetting("x", "dashscope", null, [])
            { ChatEndpoint = "https://example.test/chat" }), "DashScope endpoint rule");

        // A new adapter registers, discovers and creates a provider without touching the generic factory.
        var supplier = new LoopbackSupplier();
        var registry = new SupplierRegistry([supplier]);
        Check(registry.Get(supplier.Id) == supplier && registry.ListTypes().ContainsKey(supplier.Id), "Custom adapter registration");
        var resolver = new NoCredential();
        var setting = new ProviderSetting("custom", supplier.Id, null, [new("custom-model", "chat", [new ModelProtocol("chat")])]);
        var catalog = ProviderCatalogBuilder.Build([setting], registry, ProtocolModelProvider.DefaultProtocols, new HttpClient(new LoopbackHandler()),
            resolver, current => current.Models.ToArray());
        Check(catalog.Providers.Length == 1 && catalog.Providers[0].Id == "custom" &&
            catalog.Models.Single() is { Id: "custom/custom-model", Provider: "custom", Name: "custom-model" },
            "Custom adapter failed catalog build");
        var adapter = registry.Get(supplier.Id);
        var results = await adapter.DiscoverAsync(setting, new HttpClient(new LoopbackHandler()), adapter.Authenticate(setting, resolver), default);
        Check(results.Single().Id == "custom-model", "Custom adapter discovery");

        var transport = new LoopbackHandler();
        using var http = new HttpClient(transport);
        var built = ProviderDirectory.CreateAuthenticated(supplier, setting, http, resolver);
        var call = built.BindRoute("custom-model", null, preferTools: false);
        Check(call.Binding.ProviderId == "custom" && call.Binding.Protocol == "chat", "Custom adapter bind route");
        var response = await call.Provider.CompleteAsync(new(Guid.NewGuid(), null, [new("user", "hi")], []), null, default);
        Check(response.Text == "loopback" && transport.LastRequest == "https://loopback.test/v1/chat/completions",
            "Custom adapter was not dispatched through the generic provider");

        Console.WriteLine("Suppliers: capability declarations, adapter-owned validation and custom adapter registration/build/discovery passed.");
    }

    private sealed class NoCredential : ICredentialResolver
    {
        public ValueTask<string?> ResolveAsync(CredentialRequest request, CancellationToken cancellationToken) => ValueTask.FromResult<string?>(null);
    }

    private sealed class LoopbackHandler : HttpMessageHandler
    {
        public string? LastRequest { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request.RequestUri!.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"loopback\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n",
                    Encoding.UTF8, "text/event-stream")
            });
        }
    }

    private sealed class LoopbackSupplier() : SupplierAdapter("loopback-test", "Loopback", "https://loopback.test/v1", "chat")
    {
        public override ModelSetting[] ReadModels(ProviderSetting provider, JsonElement items) =>
            [new("custom-model", "chat", [new ModelProtocol("chat")])];
        public override Task<ModelSetting[]> DiscoverAsync(ProviderSetting provider, HttpClient http,
            Func<HttpRequestMessage, CancellationToken, ValueTask> authenticate, CancellationToken ct) =>
            Task.FromResult(ReadModels(provider, default));
        public override Func<HttpRequestMessage, CancellationToken, ValueTask> Authenticate(
            ProviderSetting provider, ICredentialResolver credentials) => (_, _) => ValueTask.CompletedTask;
    }
}

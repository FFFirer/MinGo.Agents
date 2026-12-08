using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Providers;
using MinGo.Agents.Tools;

internal static class ExtensionContracts
{
    public static async Task VerifyAsync()
    {
        var protocol = new LocalProtocol("1");
        var protocols = ProtocolModelProvider.DefaultProtocols.Values.Append(protocol).ToDictionary(item => item.Id);
        var supplier = new SupplierRegistry([new LocalSupplier()]).Get("local");
        var credentials = new Credentials();
        var handler = new Transport();
        using (var http = new HttpClient(handler))
        {
            var settings = new ProviderSetting("connection", supplier.Id, null, []);
            var models = await ProviderDirectory.DiscoverAuthenticatedAsync(supplier, settings, http, credentials, default);
            Require(models.Single().Id == "model", "Supplier discovery failed.");
            var request = new ModelRequest(Guid.NewGuid(), null, [new("user", "hello")], []);
            foreach (var id in protocols.Keys)
            {
                settings = settings with { Models = [new("model", id)] };
                var provider = ProviderDirectory.CreateAuthenticated(supplier, settings, http, credentials, protocols: protocols);
                var (binding, bound) = provider.BindRoute("model", null, false);
                Require(binding.Protocol == id && provider.BindRoute("model", binding, true).Binding == binding,
                    "Route binding changed.");
                var response = await bound.CompleteAsync(request, null, default);
                Require(response.Text == "ok", $"Protocol {id} did not decode the response.");
                if (id == protocol.Id)
                {
                    protocols[id] = new LocalProtocol("2");
                    Require(provider.BindRoute("model", binding, false).Binding == binding,
                        "A caller mutated an existing provider's protocol registry.");
                    var replacement = ProviderDirectory.CreateAuthenticated(supplier, settings, http, credentials, protocols: protocols);
                    await Reject<InvalidOperationException>(() => Task.FromResult(replacement.BindRoute("model", binding, false)));
                }
            }

            Require(credentials.Requests.Count == 6 &&
                credentials.Requests.All(item => item == new CredentialRequest("connection", "local", "default")),
                "Unexpected credential scope.");
            Require(!handler.Disposed, "The provider disposed the host transport.");
        }
        Require(handler.Disposed, "The transport owner did not release the handler.");

        await VerifyMcpAsync();

        using var workspace = new TemporaryWorkspace();
        var tools = new WorkspaceTools(workspace.Path).Create().ToDictionary(tool => tool.Definition.Name);
        async Task Invoke(string name, object args) =>
            await tools[name].Execute(JsonSerializer.SerializeToElement(args), default);

        await Reject<ArgumentException>(() => Invoke(WorkspaceTools.ReadToolName, new { path = "../outside.txt" }));
        var command = await tools[WorkspaceTools.CommandToolName].Execute(
            JsonSerializer.SerializeToElement(new { kind = "other" }), default);
        Require(JsonSerializer.Deserialize<JsonElement>(command).GetProperty("status").GetString() == "not_executed",
            "An unlisted command was accepted.");
        var path = Path.Combine(workspace.Path, "note.txt");
        await File.WriteAllTextAsync(path, "before");
        await Reject<InvalidDataException>(() => Invoke(WorkspaceTools.EditToolName,
            new { path = "note.txt", revision = "stale", before = "before", after = "after" }));
        Require(await File.ReadAllTextAsync(path) == "before", "A stale edit changed the file.");
    }

    private static async Task VerifyMcpAsync()
    {
        var handler = new McpTransport();
        using var http = new HttpClient(handler);
        var connection = new McpConnection(Guid.NewGuid(), "Local", "http", "https://contracts.invalid/mcp", []);
        var original = (await connection.DiscoverAsync(http, default)).Single();
        var updated = (await (connection with { Revision = Guid.NewGuid() }).DiscoverAsync(http, default)).Single();
        Require(McpConnection.IsManagedTool(original.Definition.Name) &&
            original.Definition.Name != updated.Definition.Name, "MCP edit reused the approval alias.");
        var result = await updated.Execute(JsonSerializer.SerializeToElement(new { }), default);
        Require(result.Contains("invoked", StringComparison.Ordinal) && !handler.Disposed &&
            handler.ReleasedSessions == 3, "MCP did not release its sessions or preserve the host transport.");
    }

    private sealed class McpTransport : HttpMessageHandler
    {
        public bool Disposed { get; private set; }
        public int ReleasedSessions { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Delete)
            {
                ReleasedSessions++;
                return new(HttpStatusCode.OK);
            }
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.MethodNotAllowed);

            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var message = payload.RootElement;
            if (!message.TryGetProperty("id", out var id))
                return new(HttpStatusCode.Accepted);
            var method = message.GetProperty("method").GetString();
            if (method == "server/discover")
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent($$$"""{"jsonrpc":"2.0","id":{{{id.GetRawText()}}},"error":{"code":-32601,"message":"Method not found"}}""",
                        System.Text.Encoding.UTF8, "application/json")
                };
            var result = method switch
            {
                "initialize" => """{"protocolVersion":"2025-03-26","capabilities":{"tools":{}},"serverInfo":{"name":"local","version":"1"}}""",
                "tools/list" => """{"tools":[{"name":"lookup","inputSchema":{"type":"object"}}]}""",
                "tools/call" => """{"content":[{"type":"text","text":"invoked"}]}""",
                _ => throw new Exception($"Unexpected MCP method {method}.")
            };
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"jsonrpc":"2.0","id":{{id.GetRawText()}},"result":{{result}}}""",
                    System.Text.Encoding.UTF8, "application/json")
            };
            if (method == "initialize")
                response.Headers.Add("Mcp-Session-Id", "test-session");
            return response;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class TemporaryWorkspace : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("mingo-extension-").FullName;
        public void Dispose()
        {
            var note = System.IO.Path.Combine(Path, "note.txt");
            File.Delete(note);
            Directory.Delete(Path);
        }
    }

    private sealed class LocalSupplier() : SupplierAdapter("local", "Local", "https://contracts.invalid",
        "chat", "responses", "messages", "generate-content", "local")
    {
        public override Uri Inference(ProviderSetting provider, string protocol, string model) =>
            new(BaseUri(provider), protocol);
    }

    private sealed class LocalProtocol(string revision) : IModelProtocol
    {
        public string Id => "local";
        public string Revision => revision;

        public async IAsyncEnumerable<ModelUpdate> GenerateAsync(ProtocolCall call, [EnumeratorCancellation] CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, call.Endpoint);
            await call.Authenticate(request, ct);
            using var response = await call.Http.SendAsync(request, ct);
            yield return new ModelUpdate(await response.Content.ReadAsStringAsync(ct));
        }
    }

    private sealed class Credentials : ICredentialResolver
    {
        public List<CredentialRequest> Requests { get; } = [];
        public ValueTask<string?> ResolveAsync(CredentialRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return ValueTask.FromResult<string?>("test-key");
        }
    }

    private sealed class Transport : HttpMessageHandler
    {
        public bool Disposed { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Require(request.Headers.Authorization?.ToString() == "Bearer test-key", "Missing bearer credentials.");
            var content = request.RequestUri!.AbsolutePath switch
            {
                "/models" => """{"data":[{"id":"model"}]}""",
                "/chat" => """data: {"choices":[{"finish_reason":"stop","delta":{"content":"ok"}}]}""",
                "/responses" => """data: {"type":"response.output_text.delta","delta":"ok"}""" + "\ndata: " + """{"type":"response.completed","response":{}}""",
                "/messages" => """data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ok"}}""" + "\ndata: " + """{"type":"message_delta","delta":{"stop_reason":"end_turn"}}""" + "\ndata: " + """{"type":"message_stop"}""",
                "/generate-content" => """data: {"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"ok"}]}}]}""",
                "/local" => "ok",
                _ => throw new Exception("Unexpected endpoint.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}

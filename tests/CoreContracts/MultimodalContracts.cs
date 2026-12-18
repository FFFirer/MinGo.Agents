using System.Net;
using System.Text;
using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Providers;
using MinGo.Agents.Harness;

internal static class MultimodalContracts
{
    public static async Task VerifyAsync()
    {
        var image = AgentAttachment.FromBytes("pixel.png", Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aYfcAAAAASUVORK5CYII="));
        var text = AgentAttachment.FromBytes("notes.txt", Encoding.UTF8.GetBytes("unique attachment evidence"));
        var pdf = AgentAttachment.FromBytes("notes.pdf", Encoding.UTF8.GetBytes("%PDF-1.4\n%%EOF"));
        try { AgentAttachment.Validate([image], ["text"]); throw new Exception("Unsupported image accepted."); } catch (ArgumentException) { }
        try { AgentAttachment.FromBytes("binary", [0, 1, 0]); throw new Exception("Binary accepted as text."); } catch (ArgumentException) { }
        foreach (var protocol in new[] { "chat", "responses", "messages", "generate-content" })
        {
            var transport = new Transport();
            using var http = new HttpClient(transport);
            var provider = new ProtocolModelProvider("test", http, new Dictionary<string, ModelRoute> {
                ["model"] = new(protocol, [new(protocol, InputModalities: ["text", "image", "file"])]) },
                () => null, (id, _) => new Uri("https://fixture/" + id), false, true, null, "max_tokens");
            var bound = provider.BindRoute("model", null, false).Provider;
            var answer = await bound.CompleteAsync(new(Guid.NewGuid(), null, [new("user", "inspect") { Attachments = [text, image, pdf] }], []), null, default);
            if (answer.Text != "ok" || !HasData(transport.Payload!, image.Data) || !HasData(transport.Payload!, pdf.Data) ||
                !transport.Payload!.Contains("unique attachment evidence")) throw new Exception("Multimodal encoding failed: " + protocol);
            using var encoded = JsonDocument.Parse(transport.Payload);
            var root = encoded.RootElement;
            var parts = protocol switch { "chat" => root.GetProperty("messages")[0].GetProperty("content"),
                "responses" => root.GetProperty("input")[0].GetProperty("content"), "messages" => root.GetProperty("messages")[0].GetProperty("content"),
                _ => root.GetProperty("contents")[0].GetProperty("parts") };
            if (parts.GetArrayLength() != 4) throw new Exception("Attachment content blocks missing: " + protocol);
            var folder = Path.Combine(Path.GetTempPath(), "mingo-media-" + Guid.NewGuid().ToString("N"));
            try {
                AgentRuntime Runtime() => AgentRuntime.CreateDirect(new FileSessionStore(folder), [new ModelProviderRegistration("test", provider)],
                    [new("model", "test", "model")], tools: [], harnesses: [new("general", "General", "", [], 0)]);
                var runtime = Runtime(); var session = await runtime.CreateAsync("model", null, "general");
                await foreach (var _ in runtime.RunWithAttachmentsAsync(session.Id, "", [image, text])) { }
                var restored = Runtime();
                await foreach (var _ in restored.RunAsync(session.Id, "follow up")) { }
                var saved = (await restored.GetAsync(session.Id))!;
                if (saved.Messages[0].Attachments.Count != 2 || !HasData(transport.Payload!, image.Data)) throw new Exception("Attachment history lost on restart.");
                var estimate = saved.Runs[0].ModelCalls[0].ContextBudget!;
                if (estimate.EstimatedInputTokens < 1024 || estimate.EstimatedInputTokens > 10000) throw new Exception("Media estimate invalid.");
            } finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        }
        Console.WriteLine("Multimodal: all four protocol content blocks, capability rejection, binary validation, media budgeting and persisted follow-up history passed.");
    }
    private static bool HasData(string json, string data)
    {
        using var doc = JsonDocument.Parse(json);
        bool Find(JsonElement element) => element.ValueKind switch {
            JsonValueKind.String => element.GetString()!.EndsWith(data, StringComparison.Ordinal),
            JsonValueKind.Array => element.EnumerateArray().Any(Find),
            JsonValueKind.Object => element.EnumerateObject().Any(p => Find(p.Value)), _ => false };
        return Find(doc.RootElement);
    }
    private sealed class Transport : HttpMessageHandler
    {
        public string? Payload;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Payload = await request.Content!.ReadAsStringAsync(ct);
            var content = request.RequestUri!.AbsolutePath switch {
                "/chat" => """data: {"choices":[{"finish_reason":"stop","delta":{"content":"ok"}}]}""",
                "/responses" => """data: {"type":"response.output_text.delta","delta":"ok"}""" + "\ndata: " + """{"type":"response.completed","response":{}}""",
                "/messages" => """data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ok"}}""" + "\ndata: " + """{"type":"message_delta","delta":{"stop_reason":"end_turn"}}""" + "\ndata: " + """{"type":"message_stop"}""",
                _ => """data: {"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"ok"}]}}]}""" };
            return new(HttpStatusCode.OK) { Content = new StringContent(content) };
        }
    }
}

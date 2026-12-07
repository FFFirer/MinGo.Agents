using System.Net.Http.Json;
using System.Text.Json;
using MinGo.Agents.Core;

namespace MinGo.Agents.Tools;

public static class McpReadOnlyTool
{
    public const string Name = "mcp_read_only";
    private const string ProtocolVersion = "2025-03-26";
    private const int MaxResponseBytes = 256 * 1024;

    public static async Task<AgentTool> DiscoverAsync(HttpClient http, Uri endpoint, string toolName,
        TimeSpan timeout, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            await InitializeAsync(http, endpoint, deadline.Token);
            string? cursor = null;
            for (var page = 0; page < 16; page++)
            {
                var result = await SendAsync(http, endpoint, "tools/list", 2,
                    cursor is null ? new { } : (object)new { cursor }, deadline.Token);
                foreach (var tool in result.GetProperty("tools").EnumerateArray())
                {
                    if (tool.GetProperty("name").GetString() != toolName) continue;
                    if (!tool.TryGetProperty("annotations", out var annotations) ||
                        !annotations.TryGetProperty("readOnlyHint", out var hint) || hint.ValueKind != JsonValueKind.True)
                        throw new InvalidOperationException("The configured MCP tool must declare readOnlyHint.");
                    var schema = tool.GetProperty("inputSchema");
                    if (schema.GetProperty("type").GetString() != "object")
                        throw new InvalidOperationException("The MCP tool must have an object input schema.");
                    var description = tool.TryGetProperty("description", out var value) ? value.GetString() : null;
                    return new(new(Name, description ?? $"Call the configured MCP tool {toolName}.", schema),
                        (args, token) => CallAsync(http, endpoint, toolName, args, timeout, token));
                }
                if (!result.TryGetProperty("nextCursor", out var next) ||
                    string.IsNullOrEmpty(cursor = next.GetString())) break;
            }
            throw new InvalidOperationException("The configured MCP tool was not found.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("MCP tool discovery timed out.");
        }
    }

    private static async ValueTask<string> CallAsync(HttpClient http, Uri endpoint, string toolName,
        JsonElement args, TimeSpan timeout, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            await InitializeAsync(http, endpoint, deadline.Token);
            var result = await SendAsync(http, endpoint, "tools/call", 2,
                new { name = toolName, arguments = args }, deadline.Token);
            if (result.TryGetProperty("isError", out var error) && error.ValueKind == JsonValueKind.True)
                throw new InvalidOperationException($"MCP tool returned an error: {result.GetRawText()}");
            return result.GetRawText();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("MCP tool call timed out.");
        }
    }

    private static async Task InitializeAsync(HttpClient http, Uri endpoint, CancellationToken ct)
    {
        var result = await SendAsync(http, endpoint, "initialize", 1, new
        {
            protocolVersion = ProtocolVersion,
            capabilities = new { },
            clientInfo = new { name = "MinGo.Agents", version = "1.0" }
        }, ct);
        if (result.GetProperty("protocolVersion").GetString() != ProtocolVersion ||
            !result.GetProperty("capabilities").TryGetProperty("tools", out _))
            throw new InvalidOperationException("MCP server must support protocol 2025-03-26 and tools.");
        await SendAsync(http, endpoint, "notifications/initialized", null, new { }, ct);
    }

    private static async Task<JsonElement> SendAsync(HttpClient http, Uri endpoint, string method, int? id,
        object parameters, CancellationToken ct)
    {
        object payload = id.HasValue
            ? new { jsonrpc = "2.0", id, method, @params = parameters }
            : new { jsonrpc = "2.0", method, @params = parameters };
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(payload) };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", ProtocolVersion);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Headers.Contains("Mcp-Session-Id"))
            throw new InvalidOperationException("MCP endpoint must use stateless HTTP.");
        if (id is null) return default;
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidOperationException("MCP endpoint must return JSON responses.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxResponseBytes + 1];
        var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
        if (length > MaxResponseBytes)
            throw new InvalidOperationException("MCP response exceeds 256 KiB.");
        using var json = JsonDocument.Parse(buffer.AsMemory(0, length));
        var message = json.RootElement;
        if (message.GetProperty("jsonrpc").GetString() != "2.0" ||
            !message.GetProperty("id").TryGetInt32(out var responseId) || responseId != id)
            throw new InvalidOperationException("Invalid MCP response identifier.");
        if (message.TryGetProperty("error", out var error))
            throw new InvalidOperationException($"MCP {method} failed: {error.GetRawText()}");
        return message.GetProperty("result").Clone();
    }
}

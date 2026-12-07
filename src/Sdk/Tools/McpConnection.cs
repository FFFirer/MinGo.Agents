using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MinGo.Agents.Core;
using ModelContextProtocol.Client;

namespace MinGo.Agents.Tools;

public sealed record McpConnection(Guid Id, string Name, string Transport, string Target, string[] Arguments)
{
    // Pending approvals use the tool alias, so edited connections need new aliases.
    public Guid Revision { get; init; }

    public static bool IsManagedTool(string name) => name.StartsWith("mcp_managed_", StringComparison.Ordinal);

    public async Task<AgentTool[]> DiscoverAsync(HttpClient http, CancellationToken ct)
    {
        using var deadline = Deadline(ct);
        await using var client = await ConnectAsync(http, deadline.Token);
        var tools = await client.ListToolsAsync(cancellationToken: deadline.Token);
        return tools.Select(tool =>
        {
            var toolKey = Revision == Guid.Empty ? tool.Name : $"{Revision:N}:{tool.Name}";
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(toolKey)))[..16];
            var alias = $"mcp_managed_{Id:N}_{hash}";
            return new AgentTool(new(alias, $"[{Name}] {tool.Name}: {tool.Description}", tool.JsonSchema),
                (args, token) => InvokeAsync(http, tool.Name, args, token));
        }).ToArray();
    }

    private async ValueTask<string> InvokeAsync(HttpClient http, string name, JsonElement args, CancellationToken ct)
    {
        using var deadline = Deadline(ct);
        try
        {
            await using var client = await ConnectAsync(http, deadline.Token);
            var arguments = args.Deserialize<Dictionary<string, object?>>();
            var result = await client.CallToolAsync(name, arguments, cancellationToken: deadline.Token);
            var json = JsonSerializer.Serialize(result);
            if (json.Length > 256 * 1024) throw new InvalidOperationException("MCP tool result is too large.");
            if (result.IsError == true) throw new InvalidOperationException($"MCP tool failed: {json}");
            return json;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("MCP tool call timed out.");
        }
    }

    private Task<McpClient> ConnectAsync(HttpClient http, CancellationToken ct)
    {
        IClientTransport transport = Transport == "stdio"
            ? new StdioClientTransport(new()
            {
                Name = Name, Command = Target, Arguments = Arguments, InheritEnvironmentVariables = false,
                EnvironmentVariables = StdioClientTransportOptions.GetDefaultEnvironmentVariables()
            })
            : new HttpClientTransport(new() { Endpoint = new Uri(Target) }, http, ownsHttpClient: false);
        return McpClient.CreateAsync(transport, cancellationToken: ct);
    }

    private static CancellationTokenSource Deadline(CancellationToken ct)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        return deadline;
    }
}

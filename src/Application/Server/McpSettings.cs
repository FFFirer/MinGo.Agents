using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using MinGo.Agents.Core;
using MinGo.Agents.Tools;

internal sealed class McpSettings(IWebHostEnvironment environment, IDataProtectionProvider protection,
    HttpClient http, ILogger<McpSettings> logger)
{
    private readonly string path = Path.Combine(environment.ContentRootPath, ServerConstants.DataDirectory, "mcp.settings");
    private readonly IDataProtector protector = protection.CreateProtector("MinGo.Agents.McpSettings.v1");
    private readonly SemaphoreSlim gate = new(1);
    private volatile Entry[] entries = [];

    internal sealed record Edit(string Name, string Transport, string Target, string[]? Arguments);
    private sealed record Entry(McpConnection Connection, AgentTool[] Tools, string? Error);

    public AgentTool[] Tools() => entries.SelectMany(entry => entry.Tools).ToArray();

    public object View() => entries.Select(entry => new
    {
        entry.Connection, tools = entry.Tools.Select(tool => tool.Definition), entry.Error
    }).ToArray();

    public async Task LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(path)) return;
        var connections = JsonSerializer.Deserialize<McpConnection[]>(protector.Unprotect(await File.ReadAllTextAsync(path, ct))) ?? [];
        entries = await Task.WhenAll(connections.Select(async connection =>
        {
            try { return await DiscoverAsync(connection, ct); }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("MCP discovery failed for {Id}: {ErrorType}", connection.Id, error.GetType().Name);
                return new Entry(connection, [], "连接失败，可重试发现工具。");
            }
        }));
    }

    public async Task<object> AddAsync(Edit edit, CancellationToken ct)
    {
        var connection = CreateConnection(Guid.NewGuid(), edit);
        await gate.WaitAsync(ct);
        try
        {
            var entry = await DiscoverAsync(connection, ct);
            Save([.. entries, entry]);
            return View();
        }
        finally { gate.Release(); }
    }

    public async Task<object?> UpdateAsync(Guid id, Edit edit, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var entry = entries.FirstOrDefault(item => item.Connection.Id == id);
            if (entry is null) return null;
            var updated = await DiscoverAsync(CreateConnection(id, edit), ct);
            Save(entries.Select(item => item == entry ? updated : item).ToArray());
            return View();
        }
        finally { gate.Release(); }
    }

    private static McpConnection CreateConnection(Guid id, Edit edit)
    {
        if (string.IsNullOrWhiteSpace(edit.Name) || string.IsNullOrWhiteSpace(edit.Target) ||
            edit.Transport is not ("stdio" or "http"))
            throw new ArgumentException("请填写名称、连接类型和命令或地址。");
        if (edit.Transport == "http" &&
            (!Uri.TryCreate(edit.Target, UriKind.Absolute, out var uri) ||
             !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback) ||
             uri.UserInfo.Length != 0 || uri.Fragment.Length != 0))
            throw new ArgumentException("远程地址须使用 HTTPS 或本机回环 HTTP。");

        return new McpConnection(id, edit.Name.Trim(), edit.Transport, edit.Target.Trim(),
            edit.Transport == "stdio" ? edit.Arguments ?? [] : []) { Revision = Guid.NewGuid() };
    }

    public async Task<object?> RefreshAsync(Guid id, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var entry = entries.FirstOrDefault(item => item.Connection.Id == id);
            if (entry is null) return null;
            var updated = await DiscoverAsync(entry.Connection, ct);
            entries = entries.Select(item => item == entry ? updated : item).ToArray();
            return View();
        }
        finally { gate.Release(); }
    }

    public async Task<object?> RemoveAsync(Guid id, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (!entries.Any(entry => entry.Connection.Id == id)) return null;
            Save(entries.Where(entry => entry.Connection.Id != id).ToArray());
            return View();
        }
        finally { gate.Release(); }
    }

    private async Task<Entry> DiscoverAsync(McpConnection connection, CancellationToken ct)
    {
        var tools = await connection.DiscoverAsync(http, ct);
        var guarded = tools.Select(tool => tool with
        {
            Execute = (args, token) =>
            {
                if (!entries.Any(entry => ReferenceEquals(entry.Connection, connection) &&
                    entry.Tools.Any(current => current.Definition.Name == tool.Definition.Name)))
                    throw new InvalidOperationException("MCP tool is no longer registered.");
                return tool.Execute(args, token);
            }
        }).ToArray();
        return new(connection, guarded, null);
    }

    private void Save(Entry[] next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ServerConstants.TemporaryFileSuffix;
        try
        {
            File.WriteAllText(temporary, protector.Protect(JsonSerializer.Serialize(next.Select(entry => entry.Connection))));
            File.Move(temporary, path, overwrite: true);
            entries = next;
        }
        finally { File.Delete(temporary); }
    }

    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/settings/tools/mcp");
        group.AddEndpointFilter(async (context, next) =>
        {
            var request = context.HttpContext.Request;
            var peer = context.HttpContext.Connection.RemoteIpAddress;
            var host = request.Host.Host.Trim('[', ']');
            if (peer is null || !IPAddress.IsLoopback(peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer) ||
                !(host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                  IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address)))
                return Results.StatusCode(403);
            var origin = request.Headers.Origin.ToString();
            if (origin.Length != 0 && !string.Equals(origin, $"{request.Scheme}://{request.Host}",
                    StringComparison.OrdinalIgnoreCase))
                return Results.StatusCode(403);
            try { return await next(context); }
            catch (ArgumentException error) { return Results.BadRequest(new { message = error.Message }); }
            catch (Exception error) when (!context.HttpContext.RequestAborted.IsCancellationRequested)
            {
                app.Logger.LogWarning("MCP settings operation failed: {ErrorType}", error.GetType().Name);
                return Results.BadRequest(new { message = "MCP 操作失败。请检查连接配置和服务状态。" });
            }
        });
        group.MapGet("", (McpSettings store) => store.View());
        group.MapPost("", async (Edit edit, McpSettings store, CancellationToken ct) => Results.Ok(await store.AddAsync(edit, ct)));
        group.MapPut("/{id:guid}", async (Guid id, Edit edit, McpSettings store, CancellationToken ct) =>
            await store.UpdateAsync(id, edit, ct) is { } view ? Results.Ok(view) : Results.NotFound());
        group.MapPost("/{id:guid}/refresh", async (Guid id, McpSettings store, CancellationToken ct) =>
            await store.RefreshAsync(id, ct) is { } view ? Results.Ok(view) : Results.NotFound());
        group.MapDelete("/{id:guid}", async (Guid id, McpSettings store, CancellationToken ct) =>
            await store.RemoveAsync(id, ct) is { } view ? Results.Ok(view) : Results.NotFound());
    }
}

using System.Text.Json;
using MinGo.Agents.Harness;
using MinGo.Agents.Providers;
using MinGo.Agents.Tools;

internal static class SettingsApi
{
    internal sealed record ProviderEdit(ProviderSetting? Provider, string? ApiKey, bool ClearCredential, ModelSetting? TestModel);
    internal sealed record Credential(string? ApiKey);
    internal sealed record AddWorkspace(string? Path, bool Enable);

    public static void Map(RouteGroupBuilder settings)
    {
        settings.MapGet("/tools", (AgentRuntime agent, ToolSettings store) =>
        {
            var registered = agent.ListTools().Concat(store.WorkspaceInventory())
                .DistinctBy(tool => tool.Name).ToDictionary(tool => tool.Name, StringComparer.Ordinal);
            var workspaceEnabled = store.Workspaces().Enabled;
            var names = registered.Keys.Concat(MinGo.Agents.Tools.WorkspaceTools.Definitions.Select(tool => tool.Name));
            return names.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(name =>
            {
                var definition = registered.GetValueOrDefault(name) ??
                    MinGo.Agents.Tools.WorkspaceTools.Definitions.FirstOrDefault(tool => tool.Name == name);
                return new { name, description = definition?.Description, parameters = definition?.Parameters,
                    configured = registered.ContainsKey(name), featureDisabled = !workspaceEnabled && name.StartsWith(WorkspaceTools.ToolPrefix, StringComparison.Ordinal) };
            });
        });
        settings.MapGet("/workspaces", (ToolSettings store) => store.Workspaces());
        settings.MapPost("/workspaces", (AddWorkspace request, ToolSettings store) =>
        {
            try
            {
                var item = store.AddWorkspace(request.Path, request.Enable);
                return Results.Ok(new { selectedId = item.Id, workspaces = ApiSupport.WorkspaceChoices(store) });
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException
                or IOException or UnauthorizedAccessException)
            {
                return Results.BadRequest(new { message = "无法添加此目录。请确认工作区已启用且目录可访问。" });
            }
        });
        settings.MapGet("/workspaces/validate-directory", (string? path) =>
        {
            try { return Results.Ok(new { path = ToolSettings.NormalizeDirectory(path) }); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                or InvalidOperationException or NotSupportedException)
            {
                return Results.BadRequest(new { message = "目录不存在、无法访问或包含链接。请输入 Host 上的有效目录。" });
            }
        });
        settings.MapGet("/workspaces/directories", (string? path) =>
        {
            try
            {
                if (path == "")
                    return Results.Ok(new { path = "", parent = (string?)null,
                        ancestors = Array.Empty<object>(),
                        items = DriveInfo.GetDrives().Where(drive => drive.IsReady)
                            .Select(drive => new { name = drive.Name, path = drive.RootDirectory.FullName }).ToArray() });
                var directory = new DirectoryInfo(ToolSettings.NormalizeDirectory(path ?? ToolSettings.UserDirectory));
                var ancestors = new Stack<object>();
                for (var current = directory; current is not null; current = current.Parent)
                {
                    ancestors.Push(new { name = current.Name, path = current.FullName });
                }
                var items = directory.EnumerateDirectories("*", new EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint
                    }).OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(item => new { name = item.Name, path = item.FullName }).ToArray();
                return Results.Ok(new { path = directory.FullName, parent = directory.Parent?.FullName ?? "", ancestors, items });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                return Results.BadRequest(new { message = "无法打开此目录。" });
            }
        });
        settings.MapPut("/workspaces", (ToolSettings.WorkspaceEdit edit, ToolSettings store) =>
        {
            try { store.SaveWorkspaces(edit); return Results.Ok(store.Workspaces()); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException)
            {
                return Results.BadRequest(new { message = "请检查工作区目录和名称。更换目录时请新增工作区。" });
            }
        });
        settings.MapGet("/tools/configuration", (ToolSettings store) => store.View());
        settings.MapPut("/tools/configuration", (ToolSettings.ResearchEdit options, ToolSettings store, AgentRuntime agent) =>
        {
            try { return Results.Ok(store.Save(options, agent)); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException)
            {
                return Results.BadRequest(new { message = "请检查工作区路径、允许的主机名和检查程序参数。" });
            }
        });

        settings.MapGet("/providers", (ProviderSettings store) =>
            store.Current.Select(p => ProviderView(p, store)));
        settings.MapGet("/provider-types", (SupplierRegistry suppliers) => suppliers.ListTypes());
        settings.MapGet("/providers/{id}", (string id, ProviderSettings store) =>
            store.Current.FirstOrDefault(p => p.Id == id) is { } provider
                ? Results.Ok(ProviderView(provider, store)) : Results.NotFound(new { message = "提供商不存在。" }));
        settings.MapPost("/providers", (ProviderEdit edit, ProviderSettings store, AgentRuntime agent, CancellationToken ct) =>
            SaveProviderAsync(edit, create: true, store, agent, ct));
        settings.MapPut("/providers/{id}", (string id, ProviderEdit edit, ProviderSettings store, AgentRuntime agent, CancellationToken ct) =>
            edit.Provider?.Id == id ? SaveProviderAsync(edit, create: false, store, agent, ct) : Task.FromResult<IResult>(Results.BadRequest()));
        settings.MapDelete("/providers/{id}", async (string id, ProviderSettings store, AgentRuntime agent, CancellationToken ct) =>
            await store.RemoveAsync(id, agent, ct) ? Results.NoContent() : Results.NotFound());
        settings.MapPost("/providers/test", (ProviderEdit edit, ProviderSettings store, CancellationToken ct) =>
            ProbeProviderAsync(edit, store, false, ct));
        settings.MapPost("/providers/discover", (ProviderEdit edit, ProviderSettings store, CancellationToken ct) =>
            ProbeProviderAsync(edit, store, true, ct));
        settings.MapGet("/providers/{id}/models", async (string id, ProviderSettings store, AgentRuntime agent, CancellationToken ct) =>
        {
            var provider = store.Current.FirstOrDefault(p => p.Id == id);
            if (provider is null) return Results.NotFound();
            try { return Results.Ok(await store.DiscoverAsync(provider, agent, ct)); }
            catch (ProviderAuthenticationException) { return Results.BadRequest(new { message = "请检查提供商地址与 API 密钥配置。" }); }
            catch (HttpRequestException ex)
            {
                return Results.Problem(statusCode: 502, detail: ex.StatusCode is { } status
                    ? $"提供商拒绝列出模型（HTTP {(int)status}）。" : "无法连接提供商的模型清单接口。");
            }
            catch (JsonException) { return Results.Problem(statusCode: 502, detail: "提供商返回了无法识别的模型清单。"); }
            catch (IOException) { return Results.Problem(statusCode: 500, detail: "无法保存模型目录。"); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Results.Problem(statusCode: 504, detail: "刷新模型超时。");
            }
        });
        settings.MapPut("/providers", async (ProviderSetting[] providers, ProviderSettings store, AgentRuntime agent, CancellationToken ct) =>
        {
            try { await store.SaveAsync(providers, agent, ct); return Results.NoContent(); }
            catch (ArgumentException ex) { return Results.BadRequest(new { message = ex.Message }); }
        });
        settings.MapPut("/providers/{id}/credential", async (string id, Credential request, ProviderSettings store, CancellationToken ct) =>
        {
            if (request.ApiKey is { } key && (string.IsNullOrWhiteSpace(key) || key.Length > 4096 || key.Any(char.IsControl)))
                return Results.BadRequest(new { message = "API 密钥格式无效。" });
            try
            {
                return await store.SetCredentialAsync(id, request.ApiKey?.Trim(), ct)
                    ? Results.NoContent() : Results.NotFound();
            }
            catch (ArgumentException ex) { return Results.BadRequest(new { message = ex.Message }); }
        });
    }

    private static object ProviderView(ProviderSetting provider, ProviderSettings store) => new
    {
        provider.Id, provider.Name, provider.Kind, provider.Endpoint, Models = store.ViewModels(provider), provider.EnableTools,
        provider.UseBaseAddress, provider.DiscoverModels, provider.ModelsEndpoint, provider.ChatEndpoint,
        provider.ResponsesEndpoint, provider.Authentication, Refresh = store.RefreshStatus(provider),
        Address = store.Address(provider), HasCredential = store.HasCredential(provider)
    };

    private static async Task<IResult> SaveProviderAsync(ProviderEdit edit, bool create, ProviderSettings store,
        AgentRuntime agent, CancellationToken ct)
    {
        if (edit.Provider is not { } provider) return Results.BadRequest();
        try
        {
            var saved = await store.SaveOneAsync(provider, create, edit.ApiKey, edit.ClearCredential, agent, ct);
            return saved is null ? Results.NotFound() : Results.Ok(ProviderView(saved, store));
        }
        catch (ArgumentException ex) { return Results.BadRequest(new { message = ex.Message }); }
    }

    private static async Task<IResult> ProbeProviderAsync(ProviderEdit edit, ProviderSettings store, bool includeModels,
        CancellationToken ct)
    {
        if (edit.Provider is not { } provider) return Results.BadRequest();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var models = await store.ProbeAsync(provider, edit.ApiKey, edit.ClearCredential, deadline.Token);
            if (includeModels) return Results.Ok(models);
            if (edit.TestModel is { } model)
                await store.ProbeInferenceAsync(provider, model, edit.ApiKey, edit.ClearCredential, deadline.Token);
            return Results.Ok(new { modelCount = provider.DiscoverModels ? (int?)models.Length : null,
                inferenceTested = edit.TestModel is not null });
        }
        catch (ArgumentException ex) { return Results.BadRequest(new { message = ex.Message }); }
        catch (ProviderAuthenticationException) { return Results.BadRequest(new { message = "请检查提供商地址与 API 密钥配置。" }); }
        catch (HttpRequestException ex)
        {
            return Results.Problem(statusCode: 502, detail: ex.StatusCode is { } status
                ? $"提供商返回 HTTP {(int)status}，请检查地址和密钥。" : "无法连接提供商，请检查地址和网络。");
        }
        catch (JsonException) { return Results.Problem(statusCode: 502, detail: "提供商返回了无法识别的模型清单。"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Results.Problem(statusCode: 504, detail: "连接测试超时。");
        }
    }

}

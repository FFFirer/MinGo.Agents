using MinGo.Agents.Hosting;
using MinGo.Agents.Tools;
using MinGo.Agents.Providers;
using MinGo.Agents.Harness;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using MinGo.Agents.Core;

internal static class AgentApi
{
    private sealed record ContextConfiguration(int? ContextTokens, int? OutputTokens);
    private sealed record ContextPolicy(bool? AutoCompress);
    private sealed record ModelConfiguration(string ModelId, string? ReasoningEffort, string? Protocol, long? Revision);
    private sealed record WorkspaceConfiguration
    {
        public required Guid? WorkspaceId { get; init; }
        public required long Revision { get; init; }
    }
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void MapAgentApi(this WebApplication app)
    {
        var api = app.MapGroup("/api");
        api.AddEndpointFilter(async (context, next) =>
        {
            try { return await next(context); }
            catch (RemoteSessionOperationException) { return Results.BadRequest(new { message = "此会话由远端 Agent 管理，请使用其声明的操作。" }); }
        });
        AttachmentUploads.Map(api);
        var settings = api.MapGroup("/settings");
        settings.AddEndpointFilter(async (context, next) =>
        {
            if (!SettingsAccess.Allowed(context.HttpContext)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            return await next(context);
        });
        settings.MapWorkflows();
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
                return Results.Ok(new { selectedId = item.Id, workspaces = WorkspaceChoices(store) });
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
        api.MapGet("/workspaces", (ToolSettings store) => WorkspaceChoices(store));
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
        api.MapGet("/models", (RunHost agent) => agent.Models);
        api.MapGet("/harness-components", (ApplicationProfileCatalog catalog) => catalog.Components);
        api.MapGet("/harnesses", (RunHost agent, ToolSettings store) =>
        {
            var registered = agent.ListTools().Concat(store.WorkspaceInventory())
                .Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
            return agent.ListHarnesses().OrderByDescending(preset => preset.Id == agent.DefaultHarnessId).Select(preset => new
            {
                harnessId = preset.Id, isDefault = preset.Id == agent.DefaultHarnessId,
                defaultModel = preset.Profile?.DefaultModel, models = preset.Profile?.Models.Select(model => model.Id),
                profile = preset.Profile is { } binding ? new { binding.ExecutionId,
                    binding.ContextTokens, binding.OutputTokens,
                    components = binding.Components.Select(component => new { component.Id, component.Version }),
                    resources = binding.Resources.Select(resource => new { resource.Id, resource.Version, resource.Hash }) } : null,
                supportsWorkspace = preset.ToolNames.Any(IsWorkspaceTool), preset.Name, preset.Version, preset.Instructions, preset.ToolNames, preset.RequiredTools, preset.MaxToolRounds,
                stages = preset.Stages.Select(stage => new { stage.Id, stage.Name, stage.ToolNames, stage.MaxToolRounds }),
                missingTools = preset.ToolNames.Where(name => !registered.Contains(name)).ToArray()
            });
        });
        api.MapGet("/sessions", async (string? harnessId, SessionQueries queries, RunHost agent, CancellationToken ct) =>
            (await queries.ListAsync(harnessId, ct))
                .Select(s => new { s.Id, s.HarnessId, s.Title, s.ModelId, s.UpdatedAt, IsRunning = agent.IsRunning(s.Id),
                    PendingInteraction = s.Runs.LastOrDefault(r => r.Status == "waiting_for_human")?.Interactions
                        .LastOrDefault(i => i.Status == "pending")?.Kind }));
        api.MapGet("/sessions/{id:guid}", async (Guid id, SessionQueries queries, CancellationToken ct) =>
            await queries.GetAsync(id, ct) is { } session ? Results.Ok(PublicSession(session)) : Results.NotFound());
        SkillApi.Map(api);

        api.MapPost("/sessions", async (CreateSession request, RunHost agent, ToolSettings store, RemoteAgents remotes, CancellationToken ct) =>
        {
            if (request.BackendId is { } backend)
            {
                if (request.ModelId is not null || request.WorkspaceId is not null || request.ReasoningEffort is not null || request.HarnessId is not null)
                    return Results.BadRequest(new { message = "远端会话由远端 Agent 管理模型、工具和历史。" });
                try
                {
                    var remote = await remotes.Sessions.CreateAsync(backend, request.Title, ct);
                    return Results.Created($"/api/sessions/{remote.Id}", PublicSession(remote));
                }
                catch (ArgumentException) { return Results.BadRequest(new { message = "请选择可用的远端 Agent，会话名最多 120 字。" }); }
            }
            if (request.Title?.Length > 120)
                return Results.BadRequest(new { message = "请选择可用模型，会话名称最多 120 字。" });

            var harness = agent.ListHarnesses().FirstOrDefault(item => item.Id == request.HarnessId);
            if (harness is null)
                return Results.BadRequest(new { message = "请选择可用的 Harness。" });

            var workspaces = store.Workspaces();
            if (request.WorkspaceId is { } id && (!harness.ToolNames.Any(IsWorkspaceTool) || !workspaces.Enabled || !workspaces.Items.Any(item => item.Id == id && item.Active)))
                return Results.BadRequest(new { message = "请选择可用的工作区。" });
            try
            {
                var session = await agent.CreateAsync(request.ModelId ?? "", request.Title, harness.Id,
                    request.WorkspaceId, request.ReasoningEffort, ct);
                return Results.Created($"/api/sessions/{session.Id}", PublicSession(session));
            }
            catch (ArgumentException)
            {
                return Results.BadRequest(new { message = "请选择可用的模型、推理强度和预设所需的工作区。" });
            }
        });

        api.MapPatch("/sessions/{id:guid}", async (Guid id, RenameSession request, RunHost agent, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > 120)
                return Results.BadRequest(new { message = "会话名称需要 1–120 字。" });

            try
            {
                return await agent.RenameAsync(id, request.Title, ct) is { } session
                    ? Results.Ok(PublicSession(session)) : Results.NotFound();
            }
            catch (SessionBusyException) { return Busy(); }
        });

        api.MapDelete("/sessions/{id:guid}", async (Guid id, RunHost agent, CancellationToken ct) =>
        {
            try { return await agent.DeleteAsync(id, ct) ? Results.NoContent() : Results.NotFound(); }
            catch (SessionBusyException) { return Busy(); }
        });

        api.MapPatch("/sessions/{id:guid}/model", async (Guid id, ModelConfiguration request, RunHost agent, CancellationToken ct) =>
        {
            try {
                if (string.IsNullOrWhiteSpace(request.ModelId)) return Results.BadRequest();
                var updated = request.Revision is { } revision
                    ? await agent.ConfigureModelAsync(id, request.ModelId, request.ReasoningEffort, request.Protocol, revision, ct)
                    : await agent.ConfigureModelAsync(id, request.ModelId, request.ReasoningEffort, request.Protocol, ct);
                return updated is { } session
                    ? Results.Ok(PublicSession(session)) : Results.NotFound();
            }
            catch (SessionBusyException) { return Busy(); }
            catch (SessionRevisionConflictException) { return RevisionConflict(); }
            catch (ArgumentException) { return Results.BadRequest(new { message = "请选择可用模型、推理强度和预算。" }); }
            catch (InvalidOperationException) { return Results.Conflict(new { message = "模型协议已变更，请检查模型配置。" }); }
        });
        api.MapPatch("/sessions/{id:guid}/workspace", async (Guid id, WorkspaceConfiguration request, RunHost agent, CancellationToken ct) =>
        {
            try
            {
                var current = await agent.GetAsync(id, ct);
                if (current is null) return Results.NotFound();
                if (request.WorkspaceId is not null && !current.Plan.ToolNames.Any(IsWorkspaceTool))
                    return Results.BadRequest(new { message = "此预设不支持工作区。" });
                return await agent.ConfigureWorkspaceAsync(id, request.WorkspaceId, request.Revision, ct) is { } session
                    ? Results.Ok(PublicSession(session)) : Results.NotFound();
            }
            catch (SessionBusyException) { return Busy(); }
            catch (SessionRevisionConflictException) { return RevisionConflict(); }
            catch (ArgumentException) { return Results.BadRequest(new { message = "请选择已启用且可访问的工作区，并提供有效会话修订。" }); }
            catch (HarnessProfileCompatibilityException) { return Results.Conflict(new { message = "此会话的 Profile 执行配置已变化，请恢复原配置后继续。" }); }
        });
        api.MapGet("/sessions/{id:guid}/context", async (Guid id, RunHost agent, CancellationToken ct) =>
        {
            try { return await agent.GetContextAsync(id, ct) is { } snapshot ? Results.Ok(snapshot) : Results.NotFound(); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { message = ex.Message }); }
        });
        api.MapPatch("/sessions/{id:guid}/context/policy", async (Guid id, ContextPolicy request, RunHost agent, CancellationToken ct) =>
        {
            if (request.AutoCompress is not { } enabled) return Results.BadRequest(new { message = "请提供自动压缩开关。" });
            try { return await agent.ConfigureAutoContextAsync(id, enabled, ct) is { } session
                ? Results.Ok(PublicSession(session)) : Results.NotFound(); }
            catch (SessionBusyException) { return Busy(); }
        });
        api.MapPost("/sessions/{id:guid}/context/compress", async (Guid id, RunHost agent, CancellationToken ct) =>
        {
            try { return await agent.CompressContextAsync(id, ct) is { } session ? Results.Ok(PublicSession(session)) : Results.NotFound(); }
            catch (SessionBusyException) { return Busy(); }
            catch (ArgumentException ex) { return Results.BadRequest(new { message = ex.Message }); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { message = ex.Message }); }
            catch (HttpRequestException) { return Results.Json(new { message = "无法连接模型完成压缩，原上下文已保留。请检查连接后重试。" }, statusCode: 502); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { return Results.Json(new { message = "模型压缩超时，原上下文已保留。请稍后重试。" }, statusCode: 504); }
        });
        api.MapPatch("/sessions/{id:guid}/configuration", async (Guid id, ContextConfiguration request, RunHost agent, CancellationToken ct) =>
        {
            try
            {
                var limits = request.ContextTokens is { } window
                    ? new ModelContextLimits(window, request.OutputTokens ?? 4096) : null;
                if (request.ContextTokens is null && request.OutputTokens is not null)
                    return Results.BadRequest(new { message = "请同时提供上下文总预算。" });
                var session = request.ContextTokens is { } tokens && request.OutputTokens is null
                    ? await agent.ConfigureContextWindowAsync(id, tokens, ct)
                    : await agent.ConfigureContextAsync(id, limits, ct);
                return session is not null ? Results.Ok(PublicSession(session)) : Results.NotFound();
            }
            catch (SessionBusyException) { return Busy(); }
            catch (ArgumentException) { return Results.BadRequest(new { message = "预算需在模型配置上限内，且输出额度须为输入及安全余量留出空间。" }); }
        });
        api.MapGet("/sessions/{id:guid}/runs/{runId:guid}/tools/{reference}/result",
            async (Guid id, Guid runId, string reference, int? offset, int? limit, SessionQueries queries, CancellationToken ct) =>
            {
                var run = await queries.GetRunAsync(id, runId, ct);
                var result = run?.Tools.LastOrDefault(t => t.Call.Id == reference)?.ForPublicView().Result;
                if (result is null) return Results.NotFound();
                try { return Results.Ok(ToolResultReader.Read(result, reference, offset ?? 0, limit ?? ToolResultReader.PageSize)); }
                catch (ArgumentOutOfRangeException) { return Results.BadRequest(new { message = "读取范围无效。" }); }
            });
        InteractionApi.Map(api);
        api.MapPost("/sessions/{id:guid}/turns", StartTurn);
        api.MapPost("/sessions/{id:guid}/runs/{runId:guid}/decision", StartDecision);
        api.MapPost("/sessions/{id:guid}/runs/{runId:guid}/continue", StartContinuation);
        api.MapGet("/sessions/{id:guid}/runs/{runId:guid}/recovery", async (Guid id, Guid runId, RunHost turns, CancellationToken ct) =>
            await turns.GetRecoveryAsync(id, runId, ct) is { } recovery ? Results.Ok(recovery) : Results.NotFound());
        api.MapPost("/sessions/{id:guid}/runs/{runId:guid}/reconcile", async (Guid id, Guid runId,
            ReconciliationDecision decision, RunHost turns, CancellationToken ct) =>
        {
            try { return Results.Ok((await turns.ReconcileAsync(id, runId, decision, ct)).ForPublicView()); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (HarnessProfileCompatibilityException) { return Results.Conflict(new { message = "Profile 执行配置已变化，请恢复原配置。" }); }
            catch (ArgumentException) { return Results.BadRequest(new { message = "请选择核对结论，填写核对依据；已生效时还需填写核对结果。" }); }
            catch (SessionBusyException) { return Busy(); }
            catch (ReconciliationConflictException) { return Results.Conflict(new { message = "核对记录或运行版本已变化，请刷新后重新确认。" }); }
        });
        api.MapGet("/sessions/{id:guid}/execution", (Guid id, RunHost turns) => new { execution = turns.Current(id) });
        api.MapGet("/sessions/{id:guid}/executions/{executionId:guid}",
            (Guid id, Guid executionId, RunHost turns) =>
                turns.Find(id, executionId) is { } execution ? Results.Ok(execution.Status()) : Results.NotFound());
        api.MapGet("/sessions/{id:guid}/executions/{executionId:guid}/events", StreamExecutionAsync);
        api.MapPost("/sessions/{id:guid}/executions/{executionId:guid}/steer",
            (Guid id, Guid executionId, SteeringRequest request, RunHost turns) =>
            {
                if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > 32000)
                    return Results.BadRequest(new { message = "纠偏消息需要 1–32000 字。" });
                return turns.TrySteer(id, executionId, request.RunId, request.Text)
                    ? Results.Accepted() : Results.Conflict(new { message = "运行已变更或已有待生效的纠偏。" });
            });
        api.MapPost("/sessions/{id:guid}/executions/{executionId:guid}/stop",
            (Guid id, Guid executionId, RunHost turns) =>
                turns.Stop(id, executionId) ? Results.NoContent() : Results.NotFound());
    }

    private static bool IsWorkspaceTool(string name) => MinGo.Agents.Tools.WorkspaceTools.Definitions.Any(tool => tool.Name == name);

    private static AgentSession PublicSession(AgentSession session) => session.ForPublicView();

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

    private static async Task<IResult> StartTurn(Guid id, SendTurn request, RunHost turns, SkillSettings skills, CancellationToken ct)
    {
        if ((string.IsNullOrWhiteSpace(request.Text) && request.AttachmentIds is not { Length: > 0 }) || request.Text?.Length > 32000)
            return Results.BadRequest(new { message = "消息需要 1–32000 字。" });
        if (request.TaskId?.Trim().Length > 120 || request.TaskId?.Trim() == "~unassigned")
            return Results.BadRequest(new { message = "请输入有效任务标识，最多 120 字。" });
        if (request.SessionRevision is < 0) return Results.BadRequest(new { message = "会话修订无效。" });
        if (request.Skill is { } skill && (string.IsNullOrWhiteSpace(skill.Id) || string.IsNullOrWhiteSpace(skill.Digest)))
            return Results.BadRequest(new { code = "invalid_skill_selection", message = "请选择技能及其版本。" });

        var revision = request.SessionRevision;
        if (turns.Find(id, request.ExecutionId) is null)
        {
            var session = await turns.GetAsync(id, ct);
            if (session is null) return Results.NotFound();
            if (session.HasTurnExecution(request.ExecutionId))
                return Results.Conflict(new { code = "execution_already_accepted", message = "该请求已受理，请刷新会话查看运行记录。" });
            if (session.Runs.Any(RunRecovery.IsBlocking)) return Busy();
            if (request.SessionRevision is { } expected && session.Revision != expected) return RevisionConflict();
            if (request.Skill is not null)
            {
                if (SkillApi.CheckSelection(session, request.Skill, turns, skills) is { } error) return error;
                revision = session.Revision;
            }
        }
        else if (request.Skill is not null)
            return StartExecution(request.ExecutionId, () => true);

        AgentAttachment[] attachments;
        try { attachments = AttachmentUploads.Resolve(request.AttachmentIds); await turns.ValidateAttachmentsAsync(id, attachments, ct); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (HarnessProfileCompatibilityException) { return Results.Conflict(new { message = "此会话的 Profile 执行配置已变化，请恢复原配置后继续。" }); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or FormatException) { return Results.Json(new { message = "附件已失效或当前模型协议不支持，请移除附件或检查模型配置。" }, statusCode: 422); }
        return StartExecution(request.ExecutionId,
            () => revision is { } observed
                ? turns.Submit(request.ExecutionId, new RunTurnInput(id, request.Text ?? "", observed)
                    { TaskId = request.TaskId?.Trim(), Attachments = attachments, Skill = request.Skill })
                : turns.Submit(id, request.ExecutionId, request.Text ?? "", request.TaskId?.Trim(), attachments));
    }

    private static async Task<IResult> StartDecision(Guid id, Guid runId, ApprovalRequest request,
        RunHost turns, AgentRuntime agent, CancellationToken ct)
    {
        if (request.Id == Guid.Empty || request.Revision <= 0 || request.Approved is not { } approved)
            return Results.BadRequest(new { message = "请提供有效的审批标识、修订号和批准或拒绝决定。" });

        if (request.ExecutionId == Guid.Empty) return Results.BadRequest();
        var session = await agent.GetAsync(id, ct);
        var run = session?.Runs.FirstOrDefault(r => r.Id == runId);
        if (run?.Interactions.FirstOrDefault(i => i.Id == request.Id) is { } item)
        {
            if (item.Kind != "approval" || request.OperationId is not null && request.OperationId != item.OperationId ||
                request.ArgumentsHash is not null && request.ArgumentsHash != item.ArgumentsHash) return Results.Conflict();
            // Legacy clients expect an execution error and an unchanged approval on profile mismatch.
            if (session?.Plan.Profile is not null)
            {
                try { await agent.GetExecutionIdentityAsync(id, ct); }
                catch (HarnessProfileCompatibilityException)
                {
                    return StartExecution(request.ExecutionId, () => turns.Decide(id, request.ExecutionId, runId,
                        new(request.Id, request.Revision, approved) { OperationId = request.OperationId, ArgumentsHash = request.ArgumentsHash }));
                }
            }
            return await InteractionApi.Accept(id, runId, item.Id,
                new(item.Id, request.Revision, approved ? "approve" : "reject", ExecutionId: request.ExecutionId), agent, turns, ct);
        }
        if (run?.Interactions.Any(i => i.Status == "pending") == true) return Results.Conflict();
        var decision = new ApprovalDecision(request.Id, request.Revision, approved)
            { OperationId = request.OperationId, ArgumentsHash = request.ArgumentsHash };
        return StartExecution(request.ExecutionId,
            () => turns.Decide(id, request.ExecutionId, runId, decision));
    }

    private static async Task<IResult> StartContinuation(Guid id, Guid runId, ContinueRequest request,
        RunHost turns, CancellationToken ct)
    {
        if (request.Revision <= 0)
            return Results.BadRequest(new { message = "请提供有效的暂停版本。" });
        if (turns.Find(id, request.ExecutionId) is null)
        {
            var recovery = await turns.GetRecoveryAsync(id, runId, ct);
            if (recovery is null) return Results.NotFound();
            if (!recovery.CanContinue || recovery.Revision != request.Revision)
                return Results.Conflict(new { message = "运行尚需核对结果或版本已变化，请刷新后继续。" });
        }
        return StartExecution(request.ExecutionId,
            () => turns.Resume(id, request.ExecutionId, runId, request.Revision));
    }

    private static IResult StartExecution(Guid executionId,
        Func<bool> submit)
    {
        if (executionId == Guid.Empty)
            return Results.BadRequest(new { message = "请提供执行标识。" });
        return submit()
            ? Results.Accepted(value: new { executionId })
            : Busy();
    }

    private static async Task StreamExecutionAsync(Guid id, Guid executionId, HttpContext context,
        RunHost turns, CancellationToken disconnected, int offset = 0)
    {
        var execution = turns.Find(id, executionId);
        if (execution is null)
        {
            await Results.NotFound().ExecuteAsync(context);
            return;
        }

        try
        {
            await foreach (var update in execution.ReadAsync(offset, disconnected))
                await WriteAsync(context, update, disconnected);
        }
        catch (OperationCanceledException) when (disconnected.IsCancellationRequested) { }
        catch (IOException) when (disconnected.IsCancellationRequested) { }
        catch (RunCursorException cursor) when (!disconnected.IsCancellationRequested)
        {
            if (context.Response.HasStarted)
                await WriteAsync(context, new AgentEvent("cursor_expired"), disconnected);
            else
                await Results.Json(new { cursor.FirstOffset, cursor.NextOffset }, statusCode: 410).ExecuteAsync(context);
        }
    }


    private static async Task WriteAsync(HttpContext context, AgentEvent update, CancellationToken ct)
    {
        if (!context.Response.HasStarted)
        {
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
        }
        await context.Response.WriteAsync($"data: {JsonSerializer.Serialize(update, Json)}\n\n", ct);
        await context.Response.Body.FlushAsync(ct);
    }

    private static IResult Busy() => Results.Conflict(new { message = "此会话正在处理另一项操作。" });

    internal sealed record ProviderEdit(ProviderSetting? Provider, string? ApiKey, bool ClearCredential, ModelSetting? TestModel);
    internal sealed record Credential(string? ApiKey);
    internal sealed record CreateSession(string? ModelId, string? Title, string? HarnessId, Guid? WorkspaceId,
        string? ReasoningEffort, string? BackendId = null);
    internal sealed record AddWorkspace(string? Path, bool Enable);

    private static object WorkspaceChoices(ToolSettings store)
    {
        var view = store.Workspaces();
        return new { view.Enabled, items = view.Items.Where(item => view.Enabled && item.Active)
            .Select(item => new { item.Id, item.Name, item.Root }).ToArray() };
    }
    internal sealed record RenameSession(string? Title);
    internal sealed record SteeringRequest(Guid RunId, string? Text);
    internal sealed record ContinueRequest(int Revision, Guid ExecutionId);
    internal sealed record ApprovalRequest(Guid Id, int Revision, bool? Approved, Guid ExecutionId,
        string? OperationId = null, string? ArgumentsHash = null);
    internal sealed record SendTurn(string? Text, string? TaskId = null, Guid ExecutionId = default, string[]? AttachmentIds = null,
        long? SessionRevision = null, SkillSelection? Skill = null);
    private static IResult RevisionConflict() => Results.Conflict(new { message = "会话配置已变化，请刷新后重新确认。" });
}

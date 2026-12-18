using MinGo.Agents.Harness;
using MinGo.Agents.Hosting;
using MinGo.Agents.Tools;

internal static class SessionApi
{
    private sealed record CreateSession(string? ModelId, string? Title, string? HarnessId, Guid? WorkspaceId,
        string? ReasoningEffort, string? BackendId = null);
    private sealed record RenameSession(string? Title);
    private sealed record ModelConfiguration(string ModelId, string? ReasoningEffort, string? Protocol, long? Revision);
    private sealed record WorkspaceConfiguration
    {
        public required Guid? WorkspaceId { get; init; }
        public required long Revision { get; init; }
    }

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/workspaces", (ToolSettings store) => ApiSupport.WorkspaceChoices(store));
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
            await queries.GetAsync(id, ct) is { } session ? Results.Ok(ApiSupport.PublicSession(session)) : Results.NotFound());

        api.MapPost("/sessions", async (CreateSession request, RunHost agent, ToolSettings store, RemoteAgents remotes, CancellationToken ct) =>
        {
            if (request.BackendId is { } backend)
            {
                if (request.ModelId is not null || request.WorkspaceId is not null || request.ReasoningEffort is not null || request.HarnessId is not null)
                    return Results.BadRequest(new { message = "远端会话由远端 Agent 管理模型、工具和历史。" });
                try
                {
                    var remote = await remotes.Sessions.CreateAsync(backend, request.Title, ct);
                    return Results.Created($"/api/sessions/{remote.Id}", ApiSupport.PublicSession(remote));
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
                return Results.Created($"/api/sessions/{session.Id}", ApiSupport.PublicSession(session));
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
                    ? Results.Ok(ApiSupport.PublicSession(session)) : Results.NotFound();
            }
            catch (SessionBusyException) { return ApiSupport.Busy(); }
        });

        api.MapDelete("/sessions/{id:guid}", async (Guid id, RunHost agent, CancellationToken ct) =>
        {
            try { return await agent.DeleteAsync(id, ct) ? Results.NoContent() : Results.NotFound(); }
            catch (SessionBusyException) { return ApiSupport.Busy(); }
        });

        api.MapPatch("/sessions/{id:guid}/model", async (Guid id, ModelConfiguration request, RunHost agent, CancellationToken ct) =>
        {
            try {
                if (string.IsNullOrWhiteSpace(request.ModelId)) return Results.BadRequest();
                var updated = request.Revision is { } revision
                    ? await agent.ConfigureModelAsync(id, request.ModelId, request.ReasoningEffort, request.Protocol, revision, ct)
                    : await agent.ConfigureModelAsync(id, request.ModelId, request.ReasoningEffort, request.Protocol, ct);
                return updated is { } session
                    ? Results.Ok(ApiSupport.PublicSession(session)) : Results.NotFound();
            }
            catch (SessionBusyException) { return ApiSupport.Busy(); }
            catch (SessionRevisionConflictException) { return ApiSupport.RevisionConflict(); }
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
                    ? Results.Ok(ApiSupport.PublicSession(session)) : Results.NotFound();
            }
            catch (SessionBusyException) { return ApiSupport.Busy(); }
            catch (SessionRevisionConflictException) { return ApiSupport.RevisionConflict(); }
            catch (ArgumentException) { return Results.BadRequest(new { message = "请选择已启用且可访问的工作区，并提供有效会话修订。" }); }
            catch (HarnessProfileCompatibilityException) { return Results.Conflict(new { message = "此会话的 Profile 执行配置已变化，请恢复原配置后继续。" }); }
        });
    }

    private static bool IsWorkspaceTool(string name) => WorkspaceTools.Definitions.Any(tool => tool.Name == name);
}

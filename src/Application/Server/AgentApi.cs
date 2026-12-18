using MinGo.Agents.Harness;

internal static class AgentApi
{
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
        SettingsApi.Map(settings);
        SessionApi.Map(api);
        SkillApi.Map(api);
        ContextApi.Map(api);
        InteractionApi.Map(api);
        RunApi.Map(api);
    }
}

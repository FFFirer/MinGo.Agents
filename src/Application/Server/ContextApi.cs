using MinGo.Agents.Core;
using MinGo.Agents.Harness;
using MinGo.Agents.Hosting;

internal static class ContextApi
{
    private sealed record ContextConfiguration(int? ContextTokens, int? OutputTokens);
    private sealed record ContextPolicy(bool? AutoCompress);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/sessions/{id:guid}/context", async (Guid id, RunHost agent, CancellationToken ct) =>
        {
            try { return await agent.GetContextAsync(id, ct) is { } snapshot ? Results.Ok(snapshot) : Results.NotFound(); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { message = ex.Message }); }
        });
        api.MapPatch("/sessions/{id:guid}/context/policy", async (Guid id, ContextPolicy request, RunHost agent, CancellationToken ct) =>
        {
            if (request.AutoCompress is not { } enabled) return Results.BadRequest(new { message = "请提供自动压缩开关。" });
            try { return await agent.ConfigureAutoContextAsync(id, enabled, ct) is { } session
                ? Results.Ok(ApiSupport.PublicSession(session)) : Results.NotFound(); }
            catch (SessionBusyException) { return ApiSupport.Busy(); }
        });
        api.MapPost("/sessions/{id:guid}/context/compress", async (Guid id, RunHost agent, CancellationToken ct) =>
        {
            try { return await agent.CompressContextAsync(id, ct) is { } session ? Results.Ok(ApiSupport.PublicSession(session)) : Results.NotFound(); }
            catch (SessionBusyException) { return ApiSupport.Busy(); }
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
                return session is not null ? Results.Ok(ApiSupport.PublicSession(session)) : Results.NotFound();
            }
            catch (SessionBusyException) { return ApiSupport.Busy(); }
            catch (ArgumentException) { return Results.BadRequest(new { message = "预算需在模型配置上限内，且输出额度须为输入及安全余量留出空间。" }); }
        });
    }
}

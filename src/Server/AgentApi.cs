using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using MinGo.Agents.Core;

internal static class AgentApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void MapAgentApi(this WebApplication app)
    {
        var api = app.MapGroup("/api");
        api.MapGet("/models", (AgentRuntime agent) => agent.Models);
        api.MapGet("/sessions", async (AgentRuntime agent, CancellationToken ct) =>
            (await agent.ListAsync(ct)).Select(s => new { s.Id, s.Title, s.ModelId, s.UpdatedAt }));
        api.MapGet("/sessions/{id:guid}", async (Guid id, AgentRuntime agent, CancellationToken ct) =>
            await agent.GetAsync(id, ct) is { } session ? Results.Ok(session) : Results.NotFound());

        api.MapPost("/sessions", async (CreateSession request, AgentRuntime agent, CancellationToken ct) =>
        {
            if (!agent.Models.Any(model => model.Id == request.ModelId) || request.Title?.Length > 120)
                return Results.BadRequest(new { message = "请选择可用模型，会话名称最多 120 字。" });

            var session = await agent.CreateAsync(request.ModelId!, request.Title, ct);
            return Results.Created($"/api/sessions/{session.Id}", session);
        });

        api.MapPatch("/sessions/{id:guid}", async (Guid id, RenameSession request, AgentRuntime agent, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > 120)
                return Results.BadRequest(new { message = "会话名称需要 1–120 字。" });

            try
            {
                return await agent.RenameAsync(id, request.Title, ct) is { } session
                    ? Results.Ok(session) : Results.NotFound();
            }
            catch (SessionBusyException) { return Busy(); }
        });

        api.MapDelete("/sessions/{id:guid}", async (Guid id, AgentRuntime agent, CancellationToken ct) =>
        {
            try { return await agent.DeleteAsync(id, ct) ? Results.NoContent() : Results.NotFound(); }
            catch (SessionBusyException) { return Busy(); }
        });

        api.MapPost("/sessions/{id:guid}/turns", StreamAsync);
    }

    private static async Task StreamAsync(Guid id, SendTurn request, AgentRuntime agent,
        HttpContext context, ILogger<AgentRuntime> logger, CancellationToken disconnected)
    {
        if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > 32000)
        {
            await Results.BadRequest(new { message = "消息需要 1–32000 字。" }).ExecuteAsync(context);
            return;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(disconnected);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            await foreach (var update in agent.RunAsync(id, request.Text, deadline.Token))
                await WriteAsync(context, update, deadline.Token);
        }
        catch (OperationCanceledException) when (disconnected.IsCancellationRequested) { }
        catch (SessionBusyException) when (!context.Response.HasStarted) { await Busy().ExecuteAsync(context); }
        catch (KeyNotFoundException) when (!context.Response.HasStarted) { await Results.NotFound().ExecuteAsync(context); }
        catch (Exception exception)
        {
            logger.LogWarning("Turn failed for session {SessionId} ({ErrorType})", id, exception.GetType().Name);
            var message = deadline.IsCancellationRequested ? "生成超时。" : "生成失败，请检查模型配置后重试。";
            if (context.Response.HasStarted)
                await WriteAsync(context, new AgentEvent("error", message), disconnected);
            else
                await Results.Problem(detail: message, statusCode: deadline.IsCancellationRequested ? 504 : 502)
                    .ExecuteAsync(context);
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

    internal sealed record CreateSession(string? ModelId, string? Title);
    internal sealed record RenameSession(string? Title);
    internal sealed record SendTurn(string? Text);
}

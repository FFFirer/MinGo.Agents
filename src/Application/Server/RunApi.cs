using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;
using MinGo.Agents.Hosting;

internal static class RunApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal sealed record SteeringRequest(Guid RunId, string? Text);
    internal sealed record ContinueRequest(int Revision, Guid ExecutionId);
    internal sealed record ApprovalRequest(Guid Id, int Revision, bool? Approved, Guid ExecutionId,
        string? OperationId = null, string? ArgumentsHash = null);
    internal sealed record SendTurn(string? Text, string? TaskId = null, Guid ExecutionId = default, string[]? AttachmentIds = null,
        long? SessionRevision = null, SkillSelection? Skill = null);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/sessions/{id:guid}/runs/{runId:guid}/tools/{reference}/result",
            async (Guid id, Guid runId, string reference, int? offset, int? limit, SessionQueries queries, CancellationToken ct) =>
            {
                var run = await queries.GetRunAsync(id, runId, ct);
                var result = run?.Tools.LastOrDefault(t => t.Call.Id == reference)?.ForPublicView().Result;
                if (result is null) return Results.NotFound();
                try { return Results.Ok(ToolResultReader.Read(result, reference, offset ?? 0, limit ?? ToolResultReader.PageSize)); }
                catch (ArgumentOutOfRangeException) { return Results.BadRequest(new { message = "读取范围无效。" }); }
            });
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
            catch (SessionBusyException) { return ApiSupport.Busy(); }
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
            if (session.Runs.Any(RunRecovery.IsBlocking)) return ApiSupport.Busy();
            if (request.SessionRevision is { } expected && session.Revision != expected) return ApiSupport.RevisionConflict();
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
            : ApiSupport.Busy();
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
}

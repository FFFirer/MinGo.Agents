using System.Text.Json;
using System.Text.Json.Serialization;
using MinGo.Agents.Harness;
using MinGo.Agents.Hosting;

internal static class InteractionApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false, NumberHandling = JsonNumberHandling.Strict
    };

    public static void Map(RouteGroupBuilder api)
    {
        var group = api.MapGroup("/sessions/{id:guid}/runs/{runId:guid}/interactions");
        group.MapGet("", async (Guid id, Guid runId, SessionQueries queries, CancellationToken ct) =>
            await queries.GetRunAsync(id, runId, ct) is { } run
                ? Results.Ok(run.WithLegacyApproval().Interactions.Select(i => i.Public())) : Results.NotFound());
        group.MapGet("/{iid:guid}", async (Guid id, Guid runId, Guid iid, SessionQueries queries, CancellationToken ct) =>
            (await queries.GetRunAsync(id, runId, ct))?.WithLegacyApproval().Interactions.FirstOrDefault(i => i.Id == iid) is { } item
                ? Results.Ok(item.Public()) : Results.NotFound());
        group.MapPost("/{iid:guid}/responses", Respond);
        group.MapPost("/{iid:guid}/continue", async (Guid id, Guid runId, Guid iid, AgentRuntime agent, RunHost host, CancellationToken ct) =>
        {
            var run = (await agent.GetAsync(id, ct))?.Runs.FirstOrDefault(r => r.Id == runId);
            if (run?.Interactions.FirstOrDefault(i => i.Id == iid) is not { } item) return Results.NotFound();
            if (item.Receipt?.ResumeStatus is not ("accepted" or "started") || run.Status != "paused") return Conflict();
            var executionId = Guid.NewGuid();
            return host.Resume(id, executionId, runId, run.Revision) ? Results.Accepted(value: new { executionId }) : Conflict();
        });
        group.MapPost("/{iid:guid}/cancel", async (Guid id, Guid runId, Guid iid, int revision, AgentRuntime agent, CancellationToken ct) =>
        {
            try { await agent.CancelInteractionAsync(id, runId, iid, revision, ct); return Results.NoContent(); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception ex) when (ex is SessionBusyException or ApprovalConflictException or SessionRevisionConflictException)
            { return Conflict(); }
        });
    }

    private static IResult Conflict() => Results.Conflict(new { message = "请求已处理或版本已变化，请查看最新会话。" });

    private static async Task<IResult> Respond(Guid id, Guid runId, Guid iid, HttpRequest http,
        AgentRuntime agent, RunHost host, CancellationToken ct)
    {
        if (!http.HasJsonContentType()) return Results.StatusCode(415);
        var buffer = new byte[32769];
        var length = await http.Body.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
        if (length == buffer.Length) return Results.StatusCode(413);
        try
        {
            var submission = JsonSerializer.Deserialize<InteractionSubmission>(buffer.AsSpan(0, length), Json)
                ?? throw new ArgumentException();
            return await Accept(id, runId, iid, submission, agent, host, ct);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException)
        { return Results.BadRequest(new { message = "请检查问题、选项、必填项及回答长度。" }); }
    }

    internal static async Task<IResult> Accept(Guid id, Guid runId, Guid iid, InteractionSubmission submission,
        AgentRuntime agent, RunHost host, CancellationToken ct)
    {
        try
        {
            var (receipt, replay) = await agent.AcceptInteractionAsync(id, runId, iid, submission, ct);
            var path = $"/api/sessions/{id}/runs/{runId}/interactions/{iid}";
            if (replay) return Results.Ok(receipt);
            host.Resume(id, receipt.ExecutionId, runId, receipt.InteractionRevision);
            return Results.Accepted(path, receipt);
        }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (Exception ex) when (ex is SessionBusyException or ApprovalConflictException or SessionRevisionConflictException)
        { return Conflict(); }
    }
}

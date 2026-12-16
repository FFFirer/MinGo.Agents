using MinGo.Agents.Harness;
using MinGo.Agents.Hosting;

internal static class SkillApi
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/sessions/{id:guid}/skills", async (Guid id, RunHost turns, CancellationToken ct) =>
        {
            var session = await turns.GetAsync(id, ct);
            if (session is null) return Results.NotFound();
            try { return Results.Ok(turns.ListSkills(session)); }
            catch (HarnessProfileCompatibilityException) { return ProfileConflict(); }
        });
        api.MapPost("/sessions/{id:guid}/runs/{runId:guid}/cancel", async (Guid id, Guid runId, int revision,
            AgentRuntime agent, CancellationToken ct) =>
        {
            try { await agent.CancelPausedSkillAsync(id, runId, revision, ct); return Results.NoContent(); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception error) when (error is SessionBusyException or ApprovalConflictException or SessionRevisionConflictException)
            { return Results.Conflict(new { code = "skill_cancel_conflict", message = "运行已变化或不是可取消的暂停技能运行，请刷新会话。" }); }
        });
    }

    internal static IResult? CheckSelection(AgentSession session, SkillSelection selection, RunHost turns, SkillSettings settings)
    {
        if (session.Remote is not null) throw new RemoteSessionOperationException();
        SkillDescriptor? descriptor;
        try { descriptor = turns.ListSkills(session).FirstOrDefault(skill => skill.Id == selection.Id); }
        catch (HarnessProfileCompatibilityException) { return ProfileConflict(); }
        if (descriptor is null ? settings.HasUnapprovedVersion(session, selection.Id) : descriptor.Digest != selection.Digest)
            return Results.Conflict(new { code = "skill_version_changed", message = "技能版本已变化，请刷新后重新选择。" });
        if (descriptor is null)
            return Results.NotFound(new { code = "skill_not_found", message = "此会话无法使用选定的技能。" });
        return descriptor.Available ? null : Results.UnprocessableEntity(new
            { code = "skill_capability_missing", message = "当前会话缺少技能所需的工作区或工具，请调整配置后重试。" });
    }

    private static IResult ProfileConflict() =>
        Results.Conflict(new { code = "harness_profile_changed", message = "此会话的 Profile 执行配置已变化，请恢复原配置后继续。" });
}

using MinGo.Agents.Hosting;
using MinGo.Agents.Harness;
using MinGo.Agents.Invocation;
using MinGo.Agents.Orchestration;

internal static class WorkflowApi
{
    public static void AddWorkflows(this WebApplicationBuilder builder)
    {
        var directory = Path.GetFullPath(builder.Configuration["Agent:WorkflowDirectory"] ?? "data/workflows",
            builder.Environment.ContentRootPath);
        builder.Services.AddSingleton<IAgentInvocation>(sp => new InvocationClient(
            Path.Combine(directory, "invocations"), new LocalInvocationBackend(sp.GetRequiredService<RunHost>())));
        builder.Services.AddSingleton(sp => new SessionAgentInvocation(sp.GetRequiredService<RunHost>(),
            sp.GetRequiredService<RemoteAgents>().Sessions, sp.GetRequiredService<IAgentInvocation>()));
        builder.Services.AddSingleton<ApplicationWorkflowAgents>();
        builder.Services.AddSingleton(sp => new WorkflowExecutionServices { Agents = sp.GetRequiredService<ApplicationWorkflowAgents>() });
        builder.Services.AddSingleton(sp => new WorkflowRunner(new FileWorkflowStore(Path.Combine(directory, "runs")),
            sp.GetRequiredService<SessionAgentInvocation>(), sp.GetRequiredService<WorkflowExecutionServices>()));
    }

    public static void MapWorkflows(this RouteGroupBuilder settings)
    {
        var workflows = settings.MapGroup("/workflows");
        workflows.AddEndpointFilter(async (context, next) =>
        {
            try { return await next(context); }
            catch (Exception error) when (error is WorkflowRevisionConflictException or WorkflowTaskConflictException or RemoteAgentConflictException or SessionBusyException)
            { return Results.Conflict(new { message = "任务修订、参与者或组件身份已变化，请刷新后确认。" }); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException)
            { return Results.BadRequest(new { message = "请检查计划依赖、参与者、组件、预算和操作参数。" }); }
            catch (Exception error) when (error is IOException or HttpRequestException)
            { return Results.Problem(statusCode: 503, detail: "任务状态暂不可用。操作可能已执行，请刷新查询，勿重新派发。"); }
        });
        workflows.MapGet("/agents", (ApplicationWorkflowAgents agents, CancellationToken ct) => agents.ListAsync(ct));
        workflows.MapGet("/components", (WorkflowExecutionServices services) => new
        { plans = services.Plans.Select(item => item.Component), routers = services.Routers.Select(item => item.Component), results = services.Results.Select(item => item.Component) });
        workflows.MapPost("/tasks", async (WorkflowTaskRequest request, WorkflowRunner runner, CancellationToken ct) =>
            Results.Ok(await runner.CreateTaskAsync(request, ct)));
        workflows.MapPost("/delegate", async (WorkflowDelegation request, WorkflowRunner runner, CancellationToken ct) =>
            Results.Ok(await runner.DelegateAsync(request, ct)));
        workflows.MapPost("/{id:guid}/actions", async (Guid id, WorkflowTaskAction request, WorkflowRunner runner, CancellationToken ct) =>
            await runner.ActAsync(id, request, ct) is { } snapshot ? Results.Ok(snapshot) : Results.NotFound());
        workflows.MapPost("/", async (WorkflowStep[] plan, WorkflowRunner runner, RunHost host, CancellationToken ct) =>
        {
            try
            {
                foreach (var session in plan.OfType<WorkflowStep>().Select(step => step.SessionId).Distinct())
                    if (await host.GetAsync(session, ct) is null)
                        return Results.BadRequest(new { message = $"Session {session} does not exist." });
                var snapshot = await runner.CreateAsync(plan, ct);
                return Results.Created($"/api/settings/workflows/{snapshot.Id}", snapshot);
            }
            catch (ArgumentException error) { return Results.BadRequest(new { message = error.Message }); }
        });
        workflows.MapGet("/{id:guid}", async (Guid id, WorkflowRunner runner, CancellationToken ct) =>
            await runner.GetAsync(id, ct) is { } snapshot ? Results.Ok(snapshot) : Results.NotFound());
        workflows.MapPost("/{id:guid}/advance", async (Guid id, WorkflowRunner runner, CancellationToken ct) =>
            await runner.AdvanceAsync(id, ct: ct) is { } snapshot ? Results.Ok(snapshot) : Results.NotFound());
        workflows.MapPost("/{id:guid}/resume", async (Guid id, Resume request, WorkflowRunner runner, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.StepId) || request.Revision is null or < 0)
                return Results.BadRequest(new { message = "Step ID and revision are required." });
            try
            {
                return await runner.AdvanceAsync(id, request.StepId, request.Revision, ct) is { } snapshot
                    ? Results.Ok(snapshot) : Results.NotFound();
            }
            catch (ArgumentException error) { return Results.BadRequest(new { message = error.Message }); }
        });
    }

    private sealed record Resume(string StepId, int? Revision);
}

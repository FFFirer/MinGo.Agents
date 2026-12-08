using MinGo.Agents.Hosting;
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
        builder.Services.AddSingleton(sp => new WorkflowRunner(new FileWorkflowStore(Path.Combine(directory, "runs")),
            sp.GetRequiredService<IAgentInvocation>()));
    }

    public static void MapWorkflows(this RouteGroupBuilder settings)
    {
        var workflows = settings.MapGroup("/workflows");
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

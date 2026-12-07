using System.Text.Json;
using MinGo.Agents.Invocation;

namespace MinGo.Agents.Orchestration;

public sealed record WorkflowStep(string Id, Guid SessionId, string Prompt,
    string[]? DependsOn = null, string? InputFrom = null, string? RouteFrom = null,
    string? RouteEquals = null);
public sealed record WorkflowStepSnapshot(string StepId, InvocationRequest? Request,
    string State, InvocationStatus? Invocation = null);
public sealed record WorkflowSnapshot(Guid Id, WorkflowStep[] Plan, WorkflowStepSnapshot[] Steps);

public sealed class WorkflowRunner(string directory, IAgentInvocation invocation)
{
    private readonly SemaphoreSlim gate = new(1);

    public async Task<WorkflowSnapshot> CreateAsync(WorkflowStep[] plan, CancellationToken ct = default)
    {
        var ordered = Order(plan);
        var snapshot = new WorkflowSnapshot(Guid.NewGuid(), ordered,
            ordered.Select(step => new WorkflowStepSnapshot(step.Id, null, "waiting")).ToArray());
        await SaveAsync(snapshot, ct);
        return snapshot;
    }

    public async Task<WorkflowSnapshot?> GetAsync(Guid id, CancellationToken ct = default)
    {
        try
        {
            await using var stream = new FileStream(PathFor(id), FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            return await JsonSerializer.DeserializeAsync<WorkflowSnapshot>(stream, cancellationToken: ct);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public async Task<WorkflowSnapshot?> AdvanceAsync(Guid id, string? resumeStep = null,
        int? revision = null, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            var snapshot = await GetAsync(id, ct);
            if (snapshot is null) return null;
            var steps = snapshot.Steps.ToDictionary(step => step.StepId, StringComparer.Ordinal);
            if (resumeStep is not null && !steps.ContainsKey(resumeStep))
                throw new ArgumentException("Unknown workflow step.", nameof(resumeStep));

            for (var index = 0; index < snapshot.Plan.Length; index++)
            {
                var step = snapshot.Plan[index];
                var saved = steps[step.Id];
                if (saved.State is "completed" or "skipped") continue;
                if (saved.Request is null)
                {
                    var dependencies = Dependencies(step).Select(key => steps[key]).ToArray();
                    if (dependencies.Any(item => item.State is not ("completed" or "skipped"))) continue;
                    var skip = dependencies.Any(item => item.State == "skipped") ||
                        step.RouteFrom is { } route &&
                        !string.Equals(steps[route].Invocation?.Output?.Trim(), step.RouteEquals, StringComparison.Ordinal);
                    if (skip)
                    {
                        await CommitAsync(saved with { State = "skipped" });
                        continue;
                    }
                    var prompt = step.InputFrom is { } source
                        ? step.Prompt.Replace("{output}", steps[source].Invocation?.Output ?? "", StringComparison.Ordinal)
                        : step.Prompt;
                    if (string.IsNullOrWhiteSpace(prompt))
                        throw new InvalidOperationException("The mapped prompt is empty.");
                    saved = saved with { Request = new(step.SessionId, Guid.NewGuid(), prompt), State = "dispatching" };
                    await CommitAsync(saved);
                }

                var request = saved.Request!;
                var status = await invocation.QueryAsync(request.SessionId, request.InvocationId, ct);
                if (step.Id == resumeStep && status is { State: "paused", RunId: { } runId } &&
                    revision is not null && status.Revision == revision)
                {
                    request = new(step.SessionId, Guid.NewGuid(), RunId: runId, Revision: revision);
                    saved = saved with { Request = request, State = "dispatching", Invocation = null };
                    await CommitAsync(saved);
                    status = null;
                }
                if (status is null && saved.State == "dispatching")
                {
                    // Dispatch only through the durable Invocation client. Its existing claim
                    // turns a retry into a query even if the backend response was lost.
                    status = request.RunId is null
                        ? await invocation.SubmitAsync(request, ct)
                        : await invocation.ResumeAsync(request, ct);
                }
                if (status is not null)
                    await CommitAsync(saved with { State = status.State, Invocation = status });
                if (status?.State != "completed") break;

                async Task CommitAsync(WorkflowStepSnapshot value)
                {
                    snapshot.Steps[index] = value;
                    steps[value.StepId] = value;
                    await SaveAsync(snapshot, ct);
                }
            }
            return snapshot;
        }
        finally { gate.Release(); }
    }

    private static IEnumerable<string> Dependencies(WorkflowStep step) =>
        (step.DependsOn ?? []).Concat(new[] { step.InputFrom, step.RouteFrom }.OfType<string>()).Distinct(StringComparer.Ordinal);

    private static WorkflowStep[] Order(WorkflowStep[] plan)
    {
        if (plan.Length == 0 || plan.Any(step => step is null || string.IsNullOrWhiteSpace(step.Id) ||
            step.SessionId == Guid.Empty || string.IsNullOrWhiteSpace(step.Prompt) ||
            (step.RouteFrom is null) != (step.RouteEquals is null)))
            throw new ArgumentException("Invalid workflow plan.", nameof(plan));
        var byId = plan.ToDictionary(step => step.Id, StringComparer.Ordinal);
        var remaining = new Dictionary<string, int>(StringComparer.Ordinal);
        var dependents = byId.Keys.ToDictionary(id => id, _ => new List<string>(), StringComparer.Ordinal);
        var ready = new Queue<string>();
        foreach (var step in plan)
        {
            var dependencies = Dependencies(step).ToArray();
            remaining.Add(step.Id, dependencies.Length);
            if (dependencies.Length == 0) ready.Enqueue(step.Id);
            foreach (var dependency in dependencies)
            {
                if (dependency is null || !dependents.TryGetValue(dependency, out var successors))
                    throw new ArgumentException("Unknown workflow dependency.", nameof(plan));
                successors.Add(step.Id);
            }
        }

        var ordered = new List<WorkflowStep>(plan.Length);
        while (ready.TryDequeue(out var id))
        {
            ordered.Add(byId[id]);
            foreach (var successor in dependents[id])
                if (--remaining[successor] == 0) ready.Enqueue(successor);
        }
        if (ordered.Count != plan.Length)
            throw new ArgumentException("Workflow contains a dependency cycle.", nameof(plan));
        return ordered.ToArray();
    }

    private string PathFor(Guid id) => Path.Combine(directory, $"{id:N}.json");

    private async Task SaveAsync(WorkflowSnapshot snapshot, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        var path = PathFor(snapshot.Id);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = File.Create(temporary))
            {
                await JsonSerializer.SerializeAsync(stream, snapshot, cancellationToken: ct);
                stream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}

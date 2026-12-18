using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;
using MinGo.Agents.Invocation;

internal static class SemanticsContracts
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new Exception($"Expected {typeof(T).Name}."); }

    public static async Task VerifyAsync()
    {
        // Model provider capability declaration and explicit degradation.
        Check(ModelProviderCapabilities.Default is { SupportsReasoningEffort: true, SupportsThoughtSignatureReplay: true }, "Default capabilities");
        var signed = new ToolCall("signed", "effect", "{}") { ThoughtSignature = "private" };
        var multi = new ToolCall("second", "effect", "{}");
        var request = new ModelRequest(Guid.NewGuid(), "system", [
            new("user", "hello"),
            new("assistant", "", signed) { Calls = [signed, multi] },
            new("tool", "result", multi),
            new("assistant", "done")
        ], []) { ReasoningEffort = "high", MaxOutputTokens = 128 };
        Check(ReferenceEquals(request, ModelProviderCapabilities.Default.Adapt(request)), "Default capabilities must not adapt the request.");
        var degraded = new ModelProviderCapabilities { SupportsReasoningEffort = false, SupportsThoughtSignatureReplay = false }.Adapt(request);
        Check(degraded.ReasoningEffort is null && degraded.MaxOutputTokens == 128 && degraded.SystemPrompt == "system" &&
            degraded.Messages.Count == 4 && degraded.Messages[0].Text == "hello" &&
            degraded.Messages[1].Call?.ThoughtSignature is null && degraded.Messages[1].Call?.Id == "signed" &&
            degraded.Messages[1].Calls is [{ Id: "signed", ThoughtSignature: null }, { Id: "second" }] &&
            signed.ThoughtSignature == "private", "Capability adaptation must strip only unsupported optional features.");
        Check(ModelProviderCapabilities.Default.Adapt(request) == request, "Default adapt changed the request.");

        // Wrappers forward provider capabilities and the default interface member reports support.
        IModelProvider plain = new PlainProvider();
        Check(plain.Capabilities == ModelProviderCapabilities.Default, "Default interface capability member");
        var limited = new LimitedProvider();
        Check(new PreparedModelProvider(limited, input => input).Capabilities == limited.Capabilities, "Prepared provider lost capabilities.");

        // Route resolver default semantics return an explicit unsupported result instead of throwing.
        IModelRouteResolver resolver = new BindingOnlyResolver();
        var selected = resolver.SelectRoute("model", null, false);
        Check(selected is { Binding.Protocol: "chat" }, "Default SelectRoute without protocol must bind directly.");
        Check(resolver.SelectRoute("model", "chat", false) is null, "Unsupported explicit protocol must return null.");

        // Unified response observation deduplicates unchanged metadata and ignores metadata-free updates.
        var observed = new List<ModelResponseMetadata>();
        var observation = new ModelResponseObservation((metadata, _) => { observed.Add(metadata); return ValueTask.CompletedTask; });
        var first = new ModelResponseMetadata(new ModelUsage(1, 2), "model", "upstream");
        var second = first with { Usage = new ModelUsage(3, 4) };
        await observation.DeliverAsync(first, true, default);
        await observation.DeliverAsync(first, true, default);
        await observation.DeliverAsync(second, false, default);
        await observation.DeliverAsync(second, true, default);
        Check(observed.Count == 2 && observed[0] == first && observed[1] == second, "Observation dedup mismatch.");

        // Invocation capabilities group flat flags without changing the serialized wire shape.
        var capabilities = new InvocationCapabilities(false, true)
        {
            Query = false, Cancel = false, Resume = true, Approval = true, Reconciliation = true,
            Inspection = true, ModelCalls = true, TaskResults = false
        };
        Check(capabilities.QueryCapabilities == new InvocationQueryCapabilities(false) &&
            capabilities.Control == new InvocationControlCapabilities(false, true, true, true) &&
            capabilities.InspectionCapabilities == new InvocationInspectionCapabilities(true, true, false),
            "Grouped invocation capabilities differ from the flat flags.");
        var wire = JsonSerializer.SerializeToNode(capabilities)!.AsObject();
        var keys = wire.Select(property => property.Key).Order(StringComparer.Ordinal).ToArray();
        var expected = new[] { "HarnessInterception", "IdempotentSubmission", "Query", "Inspection", "Cancel", "Resume", "Approval", "Reconciliation", "ModelCalls", "TaskResults" }
            .Order(StringComparer.Ordinal).ToArray();
        Check(keys.SequenceEqual(expected), "Invocation capabilities wire shape changed.");

        // Query disabled: recorded claims resolve to pending_confirmation without contacting the backend.
        var directory = Path.Combine(Path.GetTempPath(), "mingo-semantics-" + Guid.NewGuid().ToString("N"));
        try
        {
            var backend = new BlindBackend();
            var client = new InvocationClient(directory, backend);
            Check(await client.QueryAsync(Guid.NewGuid(), Guid.NewGuid()) is null, "Query without claim must return null.");
            var invocation = new InvocationRequest(Guid.NewGuid(), Guid.NewGuid(), "pending work");
            var submitted = await client.SubmitAsync(invocation);
            Check(submitted is { State: "pending_confirmation", RunId: null } && backend.Dispatches == 1, "Blind submit did not record a pending claim.");
            var queried = await client.QueryAsync(invocation.SessionId, invocation.InvocationId);
            Check(queried is { State: "pending_confirmation" } && backend.Queries == 0, "Disabled query contacted the backend.");
            await Reject<NotSupportedException>(() => client.CancelAsync(invocation.SessionId, invocation.InvocationId));
            await Reject<NotSupportedException>(() => client.ResumeAsync(invocation with { Prompt = null, RunId = Guid.NewGuid(), Revision = 0 }));
            await Reject<NotSupportedException>(() => client.DecideAsync(invocation with { Prompt = null, RunId = Guid.NewGuid(), Revision = 0, Decision = new(Guid.NewGuid(), true) }));
            await Reject<NotSupportedException>(() => client.ReconcileAsync(invocation with { Prompt = null, RunId = Guid.NewGuid(), Revision = 0, Reconciliation = new(Guid.NewGuid(), "applied", "evidence") }));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }

        Console.WriteLine("Semantics: provider capabilities/adaptation, route default result, observation dedup, grouped capabilities and blind query contract passed.");
    }

    private sealed class PlainProvider : IModelProvider
    {
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta, CancellationToken cancellationToken) =>
            Task.FromResult(new AgentMessage("assistant", "done"));
    }

    private sealed class LimitedProvider : IModelProvider
    {
        public ModelProviderCapabilities Capabilities { get; } = new() { SupportsReasoningEffort = false };
        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta, CancellationToken cancellationToken) =>
            Task.FromResult(new AgentMessage("assistant", "done"));
    }

    private sealed class BindingOnlyResolver : IModelRouteResolver
    {
        public (ModelRouteBinding Binding, IModelProvider Provider) BindRoute(string model, ModelRouteBinding? binding,
            bool preferTools, bool requireUnambiguous = false) =>
            (new("provider", model, binding?.Protocol ?? "chat", "1"), new PlainProvider());
    }

    private sealed class BlindBackend : IInvocationBackend
    {
        public InvocationCapabilities Capabilities { get; } = new(false, true) { Query = false, Cancel = false, Resume = false };
        public int Dispatches, Queries;
        public Task<InvocationStatus?> DispatchAsync(InvocationRequest request, CancellationToken ct) { Dispatches++; return Task.FromResult<InvocationStatus?>(null); }
        public Task<InvocationStatus?> QueryAsync(Guid sessionId, Guid invocationId, CancellationToken ct) { Queries++; return Task.FromResult<InvocationStatus?>(null); }
        public Task<InvocationStatus?> CancelAsync(Guid sessionId, Guid invocationId, CancellationToken ct) => Task.FromResult<InvocationStatus?>(null);
    }
}

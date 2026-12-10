using System.Text.Json;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;
using MinGo.Agents.Tools;

internal sealed class ApplicationProfileCatalog
{
    public object[] Components { get; private set; } = [];
    public void Configure(HarnessBuilder builder, string? path, string root, IEnumerable<AgentModel> models, IEnumerable<AgentTool> tools)
    {
        var registry = new HarnessProfileRegistry();
        foreach (var model in models) registry.AddModel(model.Id);
        foreach (var tool in tools) registry.AddTool(tool.Definition.Name, tool.Revision);
        foreach (var tool in WorkspaceTools.Definitions) registry.AddTool(tool.Name);
        var text = Schema("""{"type":"object","additionalProperties":false,"required":["text"],"properties":{"text":{"type":"string","minLength":1,"maxLength":2000}}}""");
        registry.AddComponent("response-style", "1", "module", text,
            (target, descriptor, parameters) => target.AddModule(descriptor, new StyleModule(descriptor, parameters.GetProperty("text").GetString()!)));
        registry.AddComponent("model-instructions", "1", "model", text, (target, descriptor, parameters) =>
        {
            var instruction = parameters.GetProperty("text").GetString();
            target.UseModel(descriptor, (request, delta, next, ct) => next(request with { SystemPrompt = request.SystemPrompt + "\n" + instruction }, delta, ct));
        });
        registry.AddComponent("redact", "1", "filter", Schema("""{"type":"object","additionalProperties":false,"required":["literals"],"properties":{"literals":{"type":"array","maxItems":100,"items":{"type":"string","minLength":1,"maxLength":200}},"replacement":{"type":"string","maxLength":200}}}"""),
            (target, descriptor, parameters) => target.AddTextFilter(descriptor, new RedactingTextFilter(
                parameters.GetProperty("literals").EnumerateArray().Select(item => item.GetString()!),
                parameters.TryGetProperty("replacement", out var replacement) ? replacement.GetString()! : "[redacted]")));
        registry.AddComponent("approval", "1", "authorizer", Schema("""{"type":"object","additionalProperties":false,"required":["tools"],"properties":{"tools":{"type":"array","maxItems":100,"items":{"type":"string","minLength":1}}}}"""),
            (target, descriptor, parameters) => target.AddAuthorizer(descriptor,
                new Approval(parameters.GetProperty("tools").EnumerateArray().Select(item => item.GetString()!).ToHashSet(StringComparer.Ordinal))));
        Components = registry.Describe().Cast<object>().ToArray();
        if (string.IsNullOrWhiteSpace(path)) return;
        path = Path.GetFullPath(path, root);
        HarnessProfileDocument document;
        try { document = HarnessProfileRegistry.Parse(File.ReadAllText(path)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new HarnessProfileException("$", "Cannot read the configured profile catalog.", error); }
        registry.LoadResources(document, Path.GetDirectoryName(path)!);
        builder.AddProfiles(document, registry);
    }
    private static JsonElement Schema(string json) => JsonSerializer.Deserialize<JsonElement>(json);
    private sealed class Approval(HashSet<string> tools) : IToolAuthorizer
    {
        public ValueTask<ToolAuthorization> AuthorizeAsync(ToolInvocation invocation, CancellationToken ct) =>
            ValueTask.FromResult(tools.Contains(invocation.Call.Name) ? ToolAuthorization.RequireApproval : ToolAuthorization.Allow);
    }
    private sealed class StyleModule(HarnessComponent descriptor, string text) : IHarnessModule
    {
        public void Configure(HarnessBuilder builder) => builder.UseModel(new(descriptor.Id + ":instructions", descriptor.Version),
            (request, delta, next, ct) => next(request with { SystemPrompt = request.SystemPrompt + "\n" + text }, delta, ct));
    }
}

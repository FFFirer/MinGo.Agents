using MinGo.Agents.Providers;
using System.Security.Cryptography;
using System.Text.Json;

namespace MinGo.Agents.Core;

public sealed record ModelProtocol(string Id, bool Streaming = true, bool? Tools = null,
    string[]? InputModalities = null, string? SystemPromptUpdate = null, string? ToolUpdate = null,
    int? ContextWindow = null, int? MaxOutputTokens = null)
{
    public string[]? ReasoningEfforts { get; init; }
    public string? DefaultReasoningEffort { get; init; }
}

public sealed record ModelRoute(string Protocol, ModelProtocol[]? Protocols = null);

public sealed class ProtocolModelProvider(string id, HttpClient http, IReadOnlyDictionary<string, ModelRoute> models,
    Func<string?> getApiKey, Func<string, string, Uri> endpoint, bool sendSession,
    bool enableTools, int? maxOutputTokens, string chatTokenParameter) : IModelRouteResolver
{
    internal Func<HttpRequestMessage, CancellationToken, ValueTask>? AuthenticateAsync { get; init; }
    internal string? ConnectionScope { get; init; }
    internal bool DeepSeekThinking { get; init; }

    private sealed class BoundProvider(
        ModelContextLimits contextLimits,
        Func<ModelRequest, Func<string, ValueTask>?, CancellationToken, Task<AgentMessage>> complete) : IModelProvider
    {
        public ModelContextLimits ContextLimits => contextLimits;

        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta,
            CancellationToken cancellationToken) => complete(request, onDelta, cancellationToken);
    }

    public IReadOnlyDictionary<string, IModelProtocol> Protocols { private get; init; } = DefaultProtocols;
    internal bool? IncludeUsage { get; init; }

    public (ModelRouteBinding Binding, IModelProvider Provider) BindRoute(string model, ModelRouteBinding? binding,
        bool preferTools, bool requireUnambiguous = false)
    {
        var selected = Select(model, binding?.Protocol, preferTools, requireUnambiguous && binding is null);
        var protocol = Protocols[selected.Id];
        var uri = endpoint(selected.Id, model);
        var revision = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            ConnectionScope, Endpoint = uri.AbsoluteUri, protocol.Revision, sendSession,
            enableTools, maxOutputTokens, chatTokenParameter, IncludeUsage
        })));
        var current = new ModelRouteBinding(id, model, selected.Id, revision);
        if (binding is not null && current != binding)
            throw new InvalidOperationException("The session's bound model route configuration has changed.");
        var limits = new ModelContextLimits(selected.ContextWindow ?? ModelContextLimits.Default.WindowTokens,
            maxOutputTokens ?? selected.MaxOutputTokens ?? ModelContextLimits.Default.ReservedOutputTokens);
        return (current, new BoundProvider(limits, (request, onDelta, ct) =>
        {
            if (request.ReasoningEffort is { } effort && selected.ReasoningEfforts?.Contains(effort) != true)
                throw new InvalidOperationException("The bound model protocol does not support the session's reasoning effort.");
            var call = new ProtocolCall(id, http, uri, request.SessionId, model, ModelCompletion.WithSystemPrompt(request),
                enableTools && selected.Tools != false ? request.Tools : [], maxOutputTokens, chatTokenParameter,
                sendSession ? $"ses_{request.SessionId:N}" : null, AuthenticateRequestAsync,
                IncludeUsage ?? (uri.Host is "api.openai.com" or "api.deepseek.com"))
            { ReasoningEffort = request.ReasoningEffort, DeepSeekThinking = DeepSeekThinking };
            protocol.Validate(call);
            return ModelCompletion.CollectAsync(protocol.GenerateAsync(call, ct), onDelta, ct);
        }));
    }

    private ModelProtocol Select(string model, string? boundProtocol, bool preferTools, bool requireUnambiguous)
    {
        var route = models[model];
        var available = (route.Protocols ?? [new ModelProtocol(route.Protocol)])
            .Where(candidate => Protocols.ContainsKey(candidate.Id) && candidate.Streaming &&
                (candidate.InputModalities is not { Length: > 0 } || candidate.InputModalities.Contains("text")))
            .OrderByDescending(candidate => candidate.Id == route.Protocol).ToArray();
        if (boundProtocol is not null)
            return available.FirstOrDefault(candidate => candidate.Id == boundProtocol)
                ?? throw new InvalidOperationException("The session's bound model protocol is unavailable.");
        if (requireUnambiguous && available.Length > 1)
            throw new InvalidOperationException("The paused run does not identify a unique model protocol.");
        return (enableTools && preferTools ? available.FirstOrDefault(candidate => candidate.Tools != false) : null)
            ?? available.FirstOrDefault()
            ?? throw new InvalidOperationException("No registered protocol can stream text for this model.");
    }

    public static IReadOnlyDictionary<string, IModelProtocol> DefaultProtocols { get; } =
        new IModelProtocol[] { new ChatCompletionsProtocol(), new ResponsesProtocol(), new MessagesProtocol(),
            new GenerateContentProtocol() }.ToDictionary(protocol => protocol.Id, StringComparer.Ordinal)
            .AsReadOnly();
    private ValueTask AuthenticateRequestAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (AuthenticateAsync is { } authenticate) return authenticate(request, ct);
        ConnectionAuthentication.ApplyBearer(request, getApiKey());
        return ValueTask.CompletedTask;
    }

}

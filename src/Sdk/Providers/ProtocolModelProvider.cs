using MinGo.Agents.Core;
using System.Security.Cryptography;
using System.Text.Json;

namespace MinGo.Agents.Providers;

public sealed record ModelProtocol(string Id, bool Streaming = true, bool? Tools = null,
    string[]? InputModalities = null, string? SystemPromptUpdate = null, string? ToolUpdate = null,
    int? ContextWindow = null, int? MaxOutputTokens = null)
{
    public int? MaxInputTokens { get; init; }
    public string[]? ReasoningEfforts { get; init; }
    public string? DefaultReasoningEffort { get; init; }
    public string[]? CatalogFields { get; init; }
    public string? CapacitySource { get; init; }
    public string? CapacityCheckedOn { get; init; }
}

public sealed record ModelRoute(string Protocol, ModelProtocol[]? Protocols = null);

public sealed class ProtocolModelProvider : IModelRouteResolver
{
    private readonly string id;
    private readonly HttpClient http;
    private readonly IReadOnlyDictionary<string, ModelRoute> models;
    private readonly Func<string?> getApiKey;
    private readonly Func<string, string, Uri> endpoint;
    private readonly bool sendSession;
    private readonly bool enableTools;
    private readonly int? maxOutputTokens;
    private readonly string chatTokenParameter;

    public ProtocolModelProvider(string id, HttpClient http, IReadOnlyDictionary<string, ModelRoute> models,
        Func<string?> getApiKey, Func<string, string, Uri> endpoint, bool sendSession,
        bool enableTools, int? maxOutputTokens, string chatTokenParameter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        this.id = id;
        this.http = http;
        this.models = models.ToDictionary(entry => entry.Key, entry => entry.Value with
        {
            Protocols = entry.Value.Protocols?.Select(Freeze).ToArray()
        }, StringComparer.Ordinal);
        this.getApiKey = getApiKey;
        this.endpoint = endpoint;
        this.sendSession = sendSession;
        this.enableTools = enableTools;
        this.maxOutputTokens = maxOutputTokens;
        this.chatTokenParameter = chatTokenParameter;
    }

    private static ModelProtocol Freeze(ModelProtocol value) => value with
    {
        InputModalities = value.InputModalities?.ToArray(),
        ReasoningEfforts = value.ReasoningEfforts?.ToArray(), CatalogFields = value.CatalogFields?.ToArray()
    };

    internal Func<HttpRequestMessage, CancellationToken, ValueTask>? AuthenticateAsync { get; init; }
    internal string? ConnectionScope { get; init; }
    internal bool DeepSeekThinking { get; init; }
    internal bool PreserveChatReasoning { get; init; }
    internal Action<string, string?, IDictionary<string, object>>? ConfigureChatReasoning { get; init; }

    private sealed class BoundProvider(
        ModelContextLimits contextLimits,
        IReadOnlyList<string> inputModalities,
        Func<ModelRequest, Func<string, ValueTask>?, CancellationToken, Task<AgentMessage>> complete) : IModelProvider
    {
        public ModelContextLimits ContextLimits => contextLimits;
        public IReadOnlyList<string> InputModalities => inputModalities;

        public Task<AgentMessage> CompleteAsync(ModelRequest request, Func<string, ValueTask>? onDelta,
            CancellationToken cancellationToken) => complete(request, onDelta, cancellationToken);
    }

    private readonly IReadOnlyDictionary<string, IModelProtocol> protocols = DefaultProtocols;
    public IReadOnlyDictionary<string, IModelProtocol> Protocols
    {
        private get => protocols;
        init
        {
            if (value.Any(entry => string.IsNullOrWhiteSpace(entry.Key) || entry.Key != entry.Value.Id))
                throw new ArgumentException("Protocol registration keys must match their IDs.", nameof(value));
            protocols = value.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal).AsReadOnly();
        }
    }
    internal bool? IncludeUsage { get; init; }

    public (ModelRouteBinding Binding, IModelProvider Provider) BindRoute(string model, ModelRouteBinding? binding,
        bool preferTools, bool requireUnambiguous = false)
        => Bind(model, binding, preferTools, requireUnambiguous, null);

    public (ModelRouteBinding Binding, IModelProvider Provider) SelectRoute(string model, string? protocol, bool preferTools)
        => Bind(model, null, preferTools, false, protocol);
    (ModelRouteBinding Binding, IModelProvider Provider)? IModelRouteResolver.SelectRoute(string model, string? protocol, bool preferTools)
        => SelectRoute(model, protocol, preferTools);

    private (ModelRouteBinding Binding, IModelProvider Provider) Bind(string model, ModelRouteBinding? binding,
        bool preferTools, bool requireUnambiguous, string? protocolId)
    {
        var selected = Select(model, binding?.Protocol ?? protocolId, preferTools, requireUnambiguous && binding is null);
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
        var window = selected.ContextWindow ?? ModelContextLimits.Default.WindowTokens;
        var output = maxOutputTokens ?? Math.Min(selected.MaxOutputTokens ?? 4096, Math.Min(4096, Math.Max(1, window / 4)));
        if (window < 2 || output < 1 || output >= window || selected.MaxOutputTokens is { } cap && output > cap)
            throw new InvalidOperationException("Invalid model window or output configuration.");
        var limits = new ModelContextLimits(window, output) { MaxInputTokens = selected.MaxInputTokens,
            MaxOutputTokens = selected.MaxOutputTokens, SafetyMarginTokens = Math.Min(2048, window / 20) };
        return (current, new BoundProvider(limits, selected.InputModalities ?? ["text"], (request, onDelta, ct) =>
        {
            foreach (var message in request.Messages) AgentAttachment.Validate(message.Attachments, selected.InputModalities ?? ["text"]);
            if (request.ReasoningEffort is { } effort && selected.ReasoningEfforts?.Contains(effort) != true)
                throw new InvalidOperationException("The bound model protocol does not support the session's reasoning effort.");
            var call = new ProtocolCall(id, http, uri, request.SessionId, model, ModelCompletion.WithSystemPrompt(request),
                enableTools && selected.Tools != false ? request.Tools : [], request.MaxOutputTokens ?? maxOutputTokens, chatTokenParameter,
                sendSession ? $"ses_{request.SessionId:N}" : null, AuthenticateRequestAsync,
                IncludeUsage ?? (uri.Host is "api.openai.com" or "api.deepseek.com"))
            { ReasoningEffort = request.ReasoningEffort, DeepSeekThinking = DeepSeekThinking,
                PreserveChatReasoning = PreserveChatReasoning,
                ConfigureChatReasoning = body => ConfigureChatReasoning?.Invoke(model, request.ReasoningEffort, body) };
            protocol.Validate(call);
            return ModelCompletion.CollectAsync(protocol.GenerateAsync(call, ct), onDelta, ct, request.ObserveResponse);
        }));
    }

    private ModelProtocol Select(string model, string? boundProtocol, bool preferTools, bool requireUnambiguous)
    {
        if (!models.TryGetValue(model, out var route))
            throw new InvalidOperationException($"Model '{model}' is not registered.");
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

using System.Text.Json;
using Microsoft.Extensions.AI;
using MinGo.Agents.Core;

namespace MinGo.Agents.Providers.ExtensionsAI;

/// <summary>Bidirectional adapters between MinGo <see cref="AgentTool"/> and Microsoft.Extensions.AI functions.
/// MinGo's loop retains tool execution ownership: when a tool is sent through <c>ChatClientModelProvider</c>, or to a
/// <c>ChatClientAgent</c> pipeline that must not auto-invoke tools, use declaration-only views
/// (<see cref="ToAIFunctionDeclaration"/> or <see cref="AIFunction.AsDeclarationOnly"/>).</summary>
public static class AgentToolExtensions
{
    public static AIFunction ToAIFunction(this AgentTool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return new AgentToolFunction(tool);
    }

    public static AIFunctionDeclaration ToAIFunctionDeclaration(this AgentTool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return CreateDeclaration(tool.Definition);
    }

    /// <summary>Wraps an invocable Microsoft.Extensions.AI function as a MinGo tool executed by the MinGo loop.
    /// The resulting tool declares standard semantics and revision <c>"1"</c>.</summary>
    public static AgentTool ToAgentTool(this AIFunction function)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentException.ThrowIfNullOrWhiteSpace(function.Name);
        var schema = function.JsonSchema;
        schema = schema.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? DefaultSchema() : schema.Clone();
        var definition = new AgentToolDefinition(function.Name, function.Description ?? "", schema);
        return new AgentTool(definition, async (arguments, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (arguments.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Tool arguments must be a JSON object.", nameof(arguments));
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var property in arguments.EnumerateObject())
                values[property.Name] = property.Value.Clone();
            var result = await function.InvokeAsync(new AIFunctionArguments(values), cancellationToken).ConfigureAwait(false);
            return result switch
            {
                null => "",
                string text => text,
                JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? "",
                JsonElement element => element.GetRawText(),
                _ => JsonSerializer.Serialize(result)
            };
        });
    }

    internal static AIFunctionDeclaration CreateDeclaration(AgentToolDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Name);
        return new AgentToolDeclaration(definition.Name, definition.Description, definition.Parameters);
    }

    private static JsonElement DefaultSchema() => JsonSerializer.SerializeToElement(new { type = "object" });

    private sealed class AgentToolFunction : AIFunction
    {
        private readonly AgentTool tool;
        private readonly string name;
        private readonly string description;
        private readonly JsonElement schema;

        public AgentToolFunction(AgentTool tool)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(tool.Definition.Name);
            this.tool = tool;
            name = tool.Definition.Name;
            description = tool.Definition.Description;
            schema = tool.Definition.Parameters.Clone();
        }

        public override string Name => name;
        public override string Description => description;
        public override JsonElement JsonSchema => schema;

        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(arguments);
            cancellationToken.ThrowIfCancellationRequested();
            var payload = JsonSerializer.SerializeToElement(arguments.ToDictionary(pair => pair.Key, pair => pair.Value));
            return await tool.Execute(payload, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class AgentToolDeclaration : AIFunctionDeclaration
    {
        private readonly string name;
        private readonly string description;
        private readonly JsonElement schema;

        public AgentToolDeclaration(string name, string description, JsonElement schema)
        {
            this.name = name; this.description = description; this.schema = schema.Clone();
        }

        public override string Name => name;
        public override string Description => description;
        public override JsonElement JsonSchema => schema;
    }
}

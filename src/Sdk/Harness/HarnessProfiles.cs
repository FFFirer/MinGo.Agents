using System.Text.Json;
using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

public sealed partial class HarnessBuilder
{
    private HarnessProfileDocument? profileDocument;
    private HarnessProfileRegistry? profileRegistry;
    public HarnessBuilder AddProfiles(HarnessProfileDocument document, HarnessProfileRegistry registry)
    {
        if (profileDocument is not null) throw new ArgumentException("A profile directory is already configured.");
        profileDocument = HarnessProfileRegistry.Parse(JsonSerializer.Serialize(document, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        profileRegistry = new();
        foreach (var entry in registry.Components) profileRegistry.Components.Add(entry.Key, entry.Value);
        profileRegistry.Tools.UnionWith(registry.Tools); profileRegistry.Models.UnionWith(registry.Models);
        foreach (var entry in registry.Resources) profileRegistry.Resources.Add(entry.Key, entry.Value);
        return this;
    }
    private HarnessBuilder CloneForProfile()
    {
        var copy = new HarnessBuilder();
        copy.providers.AddRange(providers); copy.models.AddRange(models); copy.tools.AddRange(tools);
        copy.generalToolSources.AddRange(generalToolSources); copy.presets.AddRange(presets); copy.approval.AddRange(approval);
        copy.runs.AddRange(runs); copy.modelCalls.AddRange(modelCalls); copy.toolCalls.AddRange(toolCalls);
        foreach (var item in components) copy.components.Add(item.Key, item.Value);
        copy.compatibility.AddRange(compatibility); copy.authorizers.AddRange(authorizers); copy.projectors.AddRange(projectors);
        copy.filters.AddRange(filters); copy.observers.AddRange(observers);
        copy.authorizerIds.AddRange(authorizerIds); copy.projectorIds.AddRange(projectorIds);
        copy.filterIds.AddRange(filterIds); copy.observerIds.AddRange(observerIds);
        return copy;
    }
    private void CompileProfiles(AgentRuntime runtime, ISessionStore store, HarnessOptions options)
    {
        if (profileDocument is not { } document) return;
        var registry = profileRegistry!;
        if (document.SchemaVersion != 1) throw new HarnessProfileException("$.schemaVersion", "Only schema version 1 is supported.");
        var ids = presets.Select(plan => plan.Id).ToHashSet(StringComparer.Ordinal);
        var compiled = new List<(AgentRuntime Runtime, HarnessDefinition Plan)>();
        for (var index = 0; index < document.Profiles.Count; index++)
        {
            var profile = document.Profiles[index]; var path = $"$.profiles[{index}]";
            try
            {
                if (string.IsNullOrWhiteSpace(profile.Id) || !ids.Add(profile.Id)) throw new HarnessProfileException(path + ".id", "Missing or duplicate preset ID.");
                if (string.IsNullOrWhiteSpace(profile.Name)) throw new HarnessProfileException(path + ".name", "A display name is required.");
                if (profile.MaxToolRounds is < 0 or > 100 || profile.ContextTokens is < 1024 || profile.OutputTokens is < 1 ||
                    profile.OutputTokens is not null && profile.ContextTokens is null || profile.OutputTokens >= profile.ContextTokens)
                    throw new HarnessProfileException(path, "Invalid tool or context budget.");
                ValidateReferences(profile.Tools, registry.Tools, path + ".tools");
                ValidateReferences(profile.Models, registry.Models, path + ".models");
                ValidateReferences(profile.Resources, registry.Resources.Keys.ToHashSet(), path + ".resources");
                if (profile.Models.Any(model => models.All(item => item.Id != model.Id)) ||
                    profile.DefaultModel is { } defaultModel && (models.All(item => item.Id != defaultModel) ||
                        profile.Models.Count > 0 && profile.Models.All(item => item.Id != defaultModel)))
                    throw new HarnessProfileException(path + ".models", "Model is unavailable or default model is outside the allowed list.");
                if (profile.ContextTokens is { } window)
                    foreach (var model in models.Where(model => profile.Models.Count == 0 || profile.Models.Any(item => item.Id == model.Id)))
                    {
                        var registration = providers.Single(item => item.Id == model.Provider);
                        var maximum = registration.Resolver?.BindRoute(model.Name, null, profile.Tools.Count > 0).Provider.ContextLimits
                            ?? registration.Provider?.ContextLimits ?? ModelContextLimits.Default;
                        var output = profile.OutputTokens ?? Math.Min(maximum.ReservedOutputTokens, Math.Max(1, window / 4));
                        var resolved = ModelContextLimits.Resolve(new(window, output), maximum);
                        if (window > maximum.WindowTokens || output > (maximum.MaxOutputTokens ?? maximum.ReservedOutputTokens) ||
                            new ContextBudget(0, window, output) { MaxInputTokens = resolved.MaxInputTokens,
                                SafetyMarginTokens = resolved.SafetyMarginTokens }.InputLimit <= 0)
                            throw new HarnessProfileException(path + ".contextTokens", "Profile budget exceeds a selected model's capability.");
                    }
                var child = CloneForProfile();
                var componentIds = new HashSet<string>(StringComparer.Ordinal);
                for (var c = 0; c < profile.Components.Count; c++)
                {
                    var item = profile.Components[c]; var location = $"{path}.components[{c}]";
                    if (!componentIds.Add(item.Id) || !registry.Components.TryGetValue((item.Id, item.Version), out var registration))
                        throw new HarnessProfileException(location, "Unknown component/version or duplicate component ID.");
                    try { ToolArguments.Validate(item.Parameters, registration.Schema); }
                    catch (Exception error) when (error is ArgumentException or JsonException or AgentExecutionException)
                    { throw new HarnessProfileException(location + ".parameters", "Parameters do not match the registered schema.", error); }
                    if (registration.Kind is not ("run" or "model" or "tool") && (item.Before.Count > 0 || item.After.Count > 0))
                        throw new HarnessProfileException(location, "Only middleware may declare ordering.");
                    // Parameters enter identity even when a trusted factory captures them in a closure.
                    var descriptor = new HarnessComponent(item.Id, item.Version + ":" + ToolArguments.Hash(item.Parameters.GetRawText()), item.Before, item.After);
                    child.compatibility.Add(HarnessComposition.Hash(new { registration.Kind, descriptor }));
                    registration.Configure(child, descriptor, item.Parameters.Clone());
                }
                var resources = profile.Resources.Select(item => registry.Resources[(item.Id, item.Version)]).ToArray();
                var executionId = HarnessComposition.Hash(new
                {
                    profile.Id, profile.Version, profile.Instructions, profile.Tools, profile.Models,
                    profile.MaxToolRounds, profile.ContextTokens, profile.OutputTokens, profile.IncludeGeneralTools,
                    Stages = profile.Stages.Select(stage => new { stage.Id, stage.Instructions, stage.ToolNames, stage.MaxToolRounds, stage.InputsFromStages }).ToArray(),
                    Components = profile.Components.Select(item => new { item.Id, item.Version, ParametersHash = ToolArguments.Hash(item.Parameters.GetRawText()), item.Before, item.After }).ToArray(),
                    Resources = resources
                });
                if (profile.AllowSkillResources)
                    executionId = HarnessComposition.Hash(new { Base = executionId, AllowSkillResources = true });
                var binding = new HarnessProfileBinding(executionId, profile.Models, profile.DefaultModel, profile.ContextTokens,
                    profile.OutputTokens, profile.Components, Array.AsReadOnly(resources)) { AllowSkillResources = profile.AllowSkillResources };
                var plan = HarnessPlan.Compile(new(profile.Id, profile.Name,
                    string.Join("\n\n", new[] { profile.Instructions }.Concat(resources.Select(resource => resource.Content)).Where(text => text.Length > 0)),
                    profile.Tools.Select(tool => tool.Id).Concat(profile.AllowSkillResources ? ["read_skill_resource"] : Array.Empty<string>()).ToArray(), profile.MaxToolRounds)
                {
                    Version = profile.Version, Profile = binding, RequiredTools = profile.Tools.Select(tool => tool.Id).ToArray(),
                    IncludeGeneralTools = profile.IncludeGeneralTools, Stages = profile.Stages
                });
                child.AddPreset(plan);
                var built = child.Build(store, options with { ModelCalls = runtime.ModelCalls });
                if (built.Models.Any(model => models.All(item => item.Id != model.Id)))
                    throw new HarnessProfileException(path, "Profiles select host models; registering new models requires host configuration.");
                compiled.Add((built, plan));
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException && error is not HarnessProfileException)
            { throw new HarnessProfileException(path, "Profile compilation failed: " + error.Message, error); }
        }
        if (document.DefaultHarness is { } selected && !ids.Contains(selected))
            throw new HarnessProfileException("$.defaultHarness", "Unknown default preset.");
        runtime.AttachProfiles(compiled, document.DefaultHarness);
    }
    private static void ValidateReferences(IReadOnlyList<HarnessProfileReference> references,
        HashSet<(string, string)> available, string path)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < references.Count; index++)
            if (!ids.Add(references[index].Id) || !available.Contains((references[index].Id, references[index].Version)))
                throw new HarnessProfileException($"{path}[{index}]", "Unknown ID/version or duplicate reference.");
    }
}

public sealed class HarnessProfileCompatibilityException() : AgentExecutionException("harness_profile_changed");

public sealed partial class AgentRuntime
{
    private readonly Dictionary<string, AgentRuntime> profileRuntimes = new(StringComparer.Ordinal);
    public string? DefaultHarnessId { get; private set; }
    internal void AttachProfiles(IEnumerable<(AgentRuntime Runtime, HarnessDefinition Plan)> profiles, string? defaultId)
    {
        foreach (var (runtime, plan) in profiles)
        {
            profileRuntimes.Add(plan.Profile!.ExecutionId, runtime);
            registrations.AddPlan(plan);
        }
        DefaultHarnessId = defaultId;
    }
    private AgentRuntime ForPlan(HarnessDefinition plan) => plan.Profile is null ? this
        : profileRuntimes.GetValueOrDefault(plan.Profile.ExecutionId) ?? throw new HarnessProfileCompatibilityException();
    private static void CheckProfileModel(HarnessDefinition plan, string modelId)
    {
        if (plan.Profile is { Models.Count: > 0 } binding && binding.Models.All(model => model.Id != modelId))
            throw new ArgumentException("The model is outside the saved profile's allowed models.");
    }
}

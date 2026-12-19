using System.Security.Cryptography;
using System.Text;
using MinGo.Agents.Core;

namespace MinGo.Agents.Harness;

/// <summary>Read-only reconstruction of the v0.2.0-rc.3 simple-builder composition identity.
/// It is used only to verify an existing durable run hash; it never participates in new identities.</summary>
internal sealed record LegacyBuilderCompatibility(bool Simple, IReadOnlyList<Func<ToolCall, bool>> ImplicitPolicies);

internal static class LegacyCompositionCompatibility
{
    internal static bool TryComputeHash(HarnessOptions options, AgentRun previous, HarnessDefinition preset,
        ModelProviderRegistration registration, IReadOnlyDictionary<string, AgentTool> allowedTools,
        SkillSnapshot? skill, out string hash)
    {
        hash = "";
        if (skill is not null || preset.Profile is not null || !options.BuilderApproval) return false;
        if (options.LegacyBuilder is not { Simple: true } legacy || legacy.ImplicitPolicies.Count == 0) return false;
        if (!IsOrdinaryApproval(previous, allowedTools)) return false;
        if (allowedTools.Values.Any(tool => tool.Semantics.Kind != ToolKind.Standard)) return false;
        var pipeline = PipelineIdentity(legacy.ImplicitPolicies);
        hash = HarnessComposition.Hash(new
        {
            Pipeline = pipeline, options.CompositionVersion,
            ToolPolicyVersion = 2,
            Approval = "harness-builder-policy-v1",
            Workspace = "",
            General = "",
            Provider = new { registration.Id, registration.Revision },
            Plan = preset,
            Tools = allowedTools.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry => new { entry.Key, entry.Value.Revision, entry.Value.Definition }).ToArray()
        });
        return true;
    }

    private static bool IsOrdinaryApproval(AgentRun previous, IReadOnlyDictionary<string, AgentTool> allowedTools) =>
        previous.Status == "waiting_for_human" && previous.ApprovalId is not null &&
        previous.PauseReason is null && previous.SkillSnapshot is null && previous.Skill is null &&
        previous.Interactions.All(interaction => interaction.Kind == "approval") &&
        previous.Tools.All(tool => tool.Status != "unknown") &&
        previous.Continuation is { Pending.Count: > 0 } continuation &&
        continuation.Pending.All(tool => tool.Status != "unknown" && allowedTools.TryGetValue(tool.Call.Name, out var registered) &&
            registered.Semantics.Kind == ToolKind.Standard);

    // Exact rc.3 pipeline shape: components contain only user components (never the newer
    // generated approval:N components), and Compatibility holds old delegate descriptions.
    private static string PipelineIdentity(IReadOnlyList<Func<ToolCall, bool>> policies) => HarnessComposition.Hash(new
    {
        Components = Array.Empty<HarnessComponent>(),
        Runs = Array.Empty<string>(),
        Models = Array.Empty<string>(),
        Tools = Array.Empty<string>(),
        Authorizers = Array.Empty<string>(),
        Projectors = Array.Empty<string>(),
        Filters = Array.Empty<string>(),
        Observers = Array.Empty<string>(),
        Compatibility = policies.Select(DescribeLegacyDelegate).ToArray(),
        HostApproval = "",
        HostGeneralTools = ""
    });

    // rc.3 HarnessComposition.Describe: method identity plus the raw method body IL hash.
    private static string DescribeLegacyDelegate(Delegate? callback) => callback is null ? "" :
        string.Join("|", callback.GetInvocationList().Select(item =>
            $"{item.Method.DeclaringType?.FullName}:{item.Method}:{Convert.ToHexString(SHA256.HashData(item.Method.GetMethodBody()?.GetILAsByteArray() ?? Encoding.UTF8.GetBytes(item.Method.Name)))}"));
}

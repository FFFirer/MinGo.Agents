using System.Reflection;
using MinGo.Agents.Harness;

/// <summary>Compatibility only for the four unchanged, reviewed phase-9 host/SDK callbacks.
/// Both signature and resolved IL fingerprint must match; other callbacks keep normal fail-closed identity.</summary>
internal static class ApplicationCompositionIdentity
{
    private static readonly (string Descriptor, string Fingerprint)[] Phase9 =
    [
        ("McpSettings:MinGo.Agents.Core.AgentTool[] Tools():7EBBCECDBB43AD580B954EB9DF92413C125E0BAA089C2D243AB24F1F527AF1A7", "DCF62DEE5F1FCDD172DAD96A07ED557F2818AF05C92D74BF2299FD794083FA74"),
        ("ToolSettings:System.Collections.Generic.IReadOnlyList`1[MinGo.Agents.Core.AgentTool] ResolveWorkspace(System.Guid):FBD8098F15CCE57731F8B428E4785763874D4478EC34F50BD94686414E2FC60B", "AECD6D5F1CA5ED9CAB0A83A99CFA36DBF6D98AB3A89B72CE2F8979307B72FA71"),
        ("Program+<>c__DisplayClass0_2:Boolean <<Main>$>b__14(MinGo.Agents.Core.ToolCall):5142A530038F5949F0BAC923430CB6239527B82E3C6A843BA3EA48DEF2F80CCF", "912646BD9A4A0A4495A6812D23741ADB27ACDE8A0916C10F20765B3159D4DA0A"),
        ("MinGo.Agents.Harness.HarnessBuilder+<>c__DisplayClass41_0:System.Collections.Generic.IReadOnlyList`1[MinGo.Agents.Core.AgentTool] <Build>b__4():870C7DDCE46B76F5F37E63D5FC08EF3AF56EF32CF0D7DF4E23C6D9AD388096E6", "257115407AA0F06D61669DD775829E496AA894A6B3F5D64FC270A9C5A6E1557C")
    ];
    public static IReadOnlyDictionary<string, string> Create()
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var type in typeof(ApplicationCompositionIdentity).Assembly.GetTypes().Concat(typeof(HarnessBuilder).Assembly.GetTypes()))
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (method.GetMethodBody() is null) continue;
                var signature = method.DeclaringType?.FullName + ":" + method + ":";
                var known = Phase9.FirstOrDefault(item => item.Descriptor.StartsWith(signature, StringComparison.Ordinal));
                if (known.Descriptor is null || HarnessCallbackIdentity.Fingerprint(method) != known.Fingerprint) continue;
                aliases.Add(HarnessCallbackIdentity.Describe(method), known.Descriptor);
            }
        return aliases;
    }
}

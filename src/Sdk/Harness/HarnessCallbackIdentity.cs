using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;

namespace MinGo.Agents.Harness;

/// <summary>Read-only fingerprints for trusted host callback versioning. Fingerprint resolves metadata operands, so token renumbering is not a code change.</summary>
public static class HarnessCallbackIdentity
{
    /// <summary>Explicit host-owned compatibility aliases. Unknown descriptors retain their original identity.</summary>
    public static string Apply(string descriptor, IReadOnlyDictionary<string, string>? aliases) =>
        aliases?.TryGetValue(descriptor, out var identity) == true ? identity : descriptor;
    internal static string[] Apply(IEnumerable<string> descriptors, IReadOnlyDictionary<string, string>? aliases) => descriptors.Select(item => Apply(item, aliases)).ToArray();
    internal static IReadOnlyDictionary<string, string>? Freeze(IReadOnlyDictionary<string, string>? aliases)
    {
        if (aliases is null) return null;
        if (aliases.Any(item => string.IsNullOrWhiteSpace(item.Key) || string.IsNullOrWhiteSpace(item.Value))) throw new ArgumentException("Callback aliases require exact nonempty descriptors.");
        return new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(new Dictionary<string, string>(aliases, StringComparer.Ordinal));
    }
    private static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.FieldType == typeof(OpCode)).Select(field => (OpCode)field.GetValue(null)!).ToDictionary(code => code.Value);
    public static string Describe(MethodInfo method) => $"{method.DeclaringType?.FullName}:{method}:{Convert.ToHexString(SHA256.HashData(method.GetMethodBody()?.GetILAsByteArray() ?? Encoding.UTF8.GetBytes(method.Name)))}";
    public static string Fingerprint(MethodInfo method)
    {
        var body = method.GetMethodBody() ?? throw new ArgumentException("A managed method body is required.");
        var bytes = body.GetILAsByteArray()!; var parts = new List<string>();
        var typeArgs = method.DeclaringType?.GetGenericArguments(); var methodArgs = method.GetGenericArguments();
        for (var offset = 0; offset < bytes.Length;)
        {
            short value = bytes[offset++];
            if (value == 0xfe) value = unchecked((short)(0xfe00 | bytes[offset++]));
            var code = Codes[value]; parts.Add(code.Name!);
            var size = code.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(bytes, offset),
                _ => 4
            };
            if (code.OperandType == OperandType.InlineString) parts.Add("string:" + method.Module.ResolveString(BitConverter.ToInt32(bytes, offset)));
            else if (code.OperandType is OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok)
            {
                var member = method.Module.ResolveMember(BitConverter.ToInt32(bytes, offset), typeArgs, methodArgs) ?? throw new InvalidDataException();
                parts.Add(member is Type type ? TypeName(type) : TypeName(member.DeclaringType!) + ":" + member);
            }
            else if (code.OperandType == OperandType.InlineSig) parts.Add(Convert.ToHexString(method.Module.ResolveSignature(BitConverter.ToInt32(bytes, offset))));
            else if (size > 0) parts.Add(Convert.ToHexString(bytes.AsSpan(offset, size)));
            offset += size;
        }
        parts.AddRange(body.LocalVariables.Select(local => $"local:{local.LocalIndex}:{TypeName(local.LocalType)}:{local.IsPinned}"));
        parts.AddRange(body.ExceptionHandlingClauses.Select(clause => $"eh:{clause.Flags}:{clause.TryOffset}:{clause.TryLength}:{clause.HandlerOffset}:{clause.HandlerLength}:" +
            (clause.Flags == ExceptionHandlingClauseOptions.Clause ? TypeName(clause.CatchType!) : clause.Flags == ExceptionHandlingClauseOptions.Filter ? clause.FilterOffset.ToString() : "")));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", parts))));
    }
    private static string TypeName(Type type) => type.IsGenericType ? type.GetGenericTypeDefinition().FullName + "[" + string.Join(",", type.GetGenericArguments().Select(TypeName)) + "]"
        : type.IsArray ? TypeName(type.GetElementType()!) + "[]" : type.FullName ?? type.Name;
}

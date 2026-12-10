using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MinGo.Agents.Harness;

public sealed class HarnessProfileException(string path, string message, Exception? inner = null)
    : ArgumentException($"{path}: {message}", inner)
{
    public string Path { get; } = path;
}

/// <summary>Only the trusted host can register executable factories. Configuration contains references and data.</summary>
public sealed class HarnessProfileRegistry
{
    internal sealed record Component(string Kind, JsonElement Schema,
        Action<HarnessBuilder, HarnessComponent, JsonElement> Configure);
    internal readonly Dictionary<(string, string), Component> Components = [];
    internal readonly HashSet<(string, string)> Tools = [], Models = [];
    internal readonly Dictionary<(string, string), HarnessInstructionSnapshot> Resources = [];
    public object[] Describe() => Components.Select(item => (object)new
        { id = item.Key.Item1, version = item.Key.Item2, kind = item.Value.Kind, parameters = item.Value.Schema }).ToArray();

    public HarnessProfileRegistry AddComponent(string id, string version, string kind, JsonElement parameters,
        Action<HarnessBuilder, HarnessComponent, JsonElement> configure)
    {
        if (kind is not ("module" or "run" or "model" or "tool" or "adapter" or "authorizer" or "projector" or "filter" or "observer"))
            throw new ArgumentException("Unknown component kind.");
        Identity(id, version); ArgumentNullException.ThrowIfNull(configure);
        if (!Components.TryAdd((id, version), new(kind, parameters.Clone(), configure))) throw new ArgumentException($"Duplicate component {id}@{version}.");
        return this;
    }
    public HarnessProfileRegistry AddTool(string id, string version = "1")
    { Identity(id, version); if (!Tools.Add((id, version))) throw new ArgumentException($"Duplicate tool {id}@{version}."); return this; }
    public HarnessProfileRegistry AddModel(string id, string version = "1")
    { Identity(id, version); if (!Models.Add((id, version))) throw new ArgumentException($"Duplicate model {id}@{version}."); return this; }
    public HarnessProfileRegistry AddResource(string id, string version, string content)
    {
        Identity(id, version);
        if (content.Length > 64000) throw new ArgumentException("Instruction resource exceeds 64000 characters.");
        var snapshot = new HarnessInstructionSnapshot(id, version, content, HarnessComposition.Hash(content));
        if (!Resources.TryAdd((id, version), snapshot)) throw new ArgumentException($"Duplicate resource {id}@{version}.");
        return this;
    }
    private static void Identity(string id, string version)
    { ArgumentException.ThrowIfNullOrWhiteSpace(id); ArgumentException.ThrowIfNullOrWhiteSpace(version); }

    public static HarnessProfileDocument Parse(string json)
    {
        try
        {
            _ = ToolArguments.Hash(json); // Reject duplicate keys recursively, including parameters.
            using var structure = JsonDocument.Parse(json);
            CheckNulls(structure.RootElement, "$", "");
            return JsonSerializer.Deserialize<HarnessProfileDocument>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                MaxDepth = 32
            }) ?? throw new HarnessProfileException("$", "Expected a profile document.");
        }
        catch (JsonException error) { throw new HarnessProfileException(error.Path ?? "$", "Invalid profile field or value.", error); }
        catch (ArgumentException error) when (error is not HarnessProfileException)
        { throw new HarnessProfileException("$", "Duplicate or invalid JSON fields.", error); }
    }

    private static void CheckNulls(JsonElement value, string path, string name)
    {
        if (name == "parameters") return; // The host's parameter schema owns nullability inside its data.
        if (value.ValueKind == JsonValueKind.Null && name is not ("defaultHarness" or "defaultModel" or "contextTokens" or "outputTokens" or "inputsFromStages"))
            throw new HarnessProfileException(path, "Null is not supported for this field.");
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject()) CheckNulls(property.Value, path + "." + property.Name, property.Name);
        if (value.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in value.EnumerateArray()) CheckNulls(item, $"{path}[{index++}]", "");
        }
    }

    public HarnessProfileRegistry LoadResources(HarnessProfileDocument document, string directory)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        for (var index = 0; index < document.ResourceFiles.Count; index++)
        {
            var item = document.ResourceFiles[index]; var location = $"$.resourceFiles[{index}]";
            try
            {
                if (Path.IsPathRooted(item.Path)) throw new ArgumentException("Resource paths must be relative.");
                var path = Path.GetFullPath(item.Path, root);
                if (!path.StartsWith(root + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new ArgumentException("Resource path leaves the profile directory.");
                for (FileSystemInfo? part = new FileInfo(path); part is not null; part = part is FileInfo file ? file.Directory : ((DirectoryInfo)part).Parent)
                {
                    if ((part.Attributes & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("Resource links are not supported.");
                    if (part.FullName == root) break;
                }
                if (new FileInfo(path).Length > 256000) throw new ArgumentException("Instruction resource is too large.");
                AddResource(item.Id, item.Version, File.ReadAllText(path, new UTF8Encoding(false, true)));
            }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
            { throw new HarnessProfileException(location, "Cannot resolve the registered instruction file.", error); }
        }
        return this;
    }
}

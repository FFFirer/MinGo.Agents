using System.Reflection;
using System.Xml.Linq;

internal static class DependencyGuard
{
    private sealed record Rule(string Project, string[] Allowed, string[] Required);

    // 每行的 Allowed 是该项目允许直接引用的 MinGo 程序集，Required 是必须声明的直接引用。
    // 禁止任何未列出的引用：新增依赖必须先改这张表，并说明分层理由。
    private static readonly Rule[] Rules =
    [
        new("MinGo.Agents.Core", [], []),
        new("MinGo.Agents.Invocation", [], []),
        new("MinGo.Agents.Harness.Abstractions", ["MinGo.Agents.Core"], ["MinGo.Agents.Core"]),
        new("MinGo.Agents.Harness", ["MinGo.Agents.Harness.Abstractions", "MinGo.Agents.Core"],
            ["MinGo.Agents.Harness.Abstractions", "MinGo.Agents.Core"]),
        new("MinGo.Agents.Harness.Sqlite", ["MinGo.Agents.Harness.Abstractions", "MinGo.Agents.Core"],
            ["MinGo.Agents.Harness.Abstractions", "MinGo.Agents.Core"]),
        new("MinGo.Agents.Skills", ["MinGo.Agents.Harness.Abstractions"], ["MinGo.Agents.Harness.Abstractions"]),
        new("MinGo.Agents.Hosting", ["MinGo.Agents.Harness", "MinGo.Agents.Harness.Abstractions", "MinGo.Agents.Invocation", "MinGo.Agents.Core"],
            ["MinGo.Agents.Harness", "MinGo.Agents.Harness.Abstractions", "MinGo.Agents.Invocation", "MinGo.Agents.Core"]),
        new("MinGo.Agents.Orchestration", ["MinGo.Agents.Invocation"], ["MinGo.Agents.Invocation"]),
        new("MinGo.Agents.Providers", ["MinGo.Agents.Core"], ["MinGo.Agents.Core"]),
        new("MinGo.Agents.Providers.ExtensionsAI", ["MinGo.Agents.Core"], ["MinGo.Agents.Core"]),
        new("MinGo.Agents.Tools", ["MinGo.Agents.Core"], ["MinGo.Agents.Core"]),
        new("MinGo.Agents.Server",
            ["MinGo.Agents.Core", "MinGo.Agents.Harness", "MinGo.Agents.Harness.Abstractions", "MinGo.Agents.Hosting",
                "MinGo.Agents.Invocation", "MinGo.Agents.Orchestration", "MinGo.Agents.Providers", "MinGo.Agents.Skills",
                "MinGo.Agents.Tools", "MinGo.Agents.Harness.Sqlite"],
            ["MinGo.Agents.Core", "MinGo.Agents.Harness", "MinGo.Agents.Harness.Abstractions", "MinGo.Agents.Hosting",
                "MinGo.Agents.Invocation", "MinGo.Agents.Orchestration", "MinGo.Agents.Providers", "MinGo.Agents.Skills",
                "MinGo.Agents.Tools", "MinGo.Agents.Harness.Sqlite"]),
        new("MinGo.Agents.Embedded", ["MinGo.Agents.Hosting", "MinGo.Agents.Providers", "MinGo.Agents.Skills"],
            ["MinGo.Agents.Hosting", "MinGo.Agents.Providers", "MinGo.Agents.Skills"])
    ];

    public static void Verify()
    {
        var root = FindRepositoryRoot();
        if (root is null)
        {
            Console.WriteLine("Dependency guard: skipped, repository root not found.");
            return;
        }

        var declared = ReadDeclaredReferences(root);
        foreach (var rule in Rules)
        {
            var references = declared.TryGetValue(rule.Project, out var found)
                ? found.References.Select(reference => reference.Name).ToHashSet(StringComparer.Ordinal)
                : [];
            foreach (var reference in references.Except(rule.Allowed, StringComparer.Ordinal))
                Check(false, $"{rule.Project} references {reference}, which is not an allowed dependency.");
            foreach (var reference in rule.Required.Except(references, StringComparer.Ordinal))
                Check(false, $"{rule.Project} does not declare {reference}.");
        }

        foreach (var (name, project) in declared)
        {
            var location = Path.GetRelativePath(root, project.Path);
            var isSdk = location.StartsWith($"src{Path.DirectorySeparatorChar}Sdk{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
            foreach (var reference in project.References)
                Check(!isSdk || !reference.Location.Contains($"{Path.DirectorySeparatorChar}Application{Path.DirectorySeparatorChar}", StringComparison.Ordinal),
                    $"{name} must not depend on the application layer.");
        }

        VerifyRuntimeReferences(declared);
        Console.WriteLine($"Dependency guard: {Rules.Length} layering rules and runtime references verified.");
    }

    // 运行时引用必须与声明一致：程序集实际引用了某个 MinGo 程序集，就必须在 csproj 里直接声明，
    // 不允许靠传递引用隐式获得。
    private static void VerifyRuntimeReferences(Dictionary<string, ProjectDeclaration> declared)
    {
        foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "MinGo.Agents.*.dll"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var assembly = Assembly.LoadFrom(file);
            foreach (var reference in assembly.GetReferencedAssemblies()
                .Where(reference => reference.Name!.StartsWith("MinGo.Agents.", StringComparison.Ordinal))
                .Select(reference => reference.Name!))
            {
                if (!declared.TryGetValue(name, out var project))
                    Check(false, $"{name} is not a known project.");
                Check(project!.References.Any(item => item.Name == reference),
                    $"{name} references {reference} without declaring it in its project file.");
            }
        }
    }

    private sealed record Reference(string Name, string Location);

    private sealed record ProjectDeclaration(string Path, IReadOnlyList<Reference> References);

    private static Dictionary<string, ProjectDeclaration> ReadDeclaredReferences(string root)
    {
        var declared = new Dictionary<string, ProjectDeclaration>(StringComparer.Ordinal);
        foreach (var project in Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, project);
            if (relative.StartsWith($"docs{Path.DirectorySeparatorChar}", StringComparison.Ordinal)) continue;
            var document = XDocument.Load(project);
            var references = new List<Reference>();
            foreach (var include in document.Descendants("ProjectReference")
                .Select(element => element.Attribute("Include")?.Value)
                .Where(value => value is not null))
            {
                var target = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project)!, include!));
                references.Add(new(Path.GetFileNameWithoutExtension(target), Path.GetRelativePath(root, target)));
            }
            declared[Path.GetFileNameWithoutExtension(project)] = new(project, references);
        }
        return declared;
    }

    private static string? FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "MinGo.Agents.slnx"))) return directory.FullName;
            directory = directory.Parent;
        }
        return null;
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}

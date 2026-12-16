using MinGo.Agents.Tools;
using Microsoft.Extensions.Options;
using MinGo.Agents.Harness;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using MinGo.Agents.Core;

internal sealed class ToolSettings(IOptionsMonitor<AgentOptions> agentOptions, IWebHostEnvironment environment,
    IDataProtectionProvider protection, HttpClient http, IEnumerable<AgentTool> extensions)
{
    private readonly object gate = new();
    private readonly string path = Path.Combine(environment.ContentRootPath, ServerConstants.DataDirectory, "tools.settings");
    private readonly IDataProtector protector = protection.CreateProtector("MinGo.Agents.ToolSettings.v1");

    public record Options(string? BraveApiKey, string[] AllowedHosts, string? WorkspaceRoot,
        bool ClearBraveKey = false,
        bool? WorkspaceEnabled = null, Workspace[]? Workspaces = null);
    public record Workspace(Guid Id, string Name, string Root, bool Active);
    public record WorkspaceEdit(bool Enabled, Workspace[] Items);
    public record ResearchEdit(string? BraveApiKey, string[] AllowedHosts, bool ClearBraveKey);

    private static WorkspaceEdit WorkspaceView(Options options) => new(
        options.WorkspaceEnabled ?? !string.IsNullOrWhiteSpace(options.WorkspaceRoot),
        options.Workspaces ?? (string.IsNullOrWhiteSpace(options.WorkspaceRoot) ? [] :
        [new Workspace(new Guid("72e950b5-c433-4b02-b1b5-daae47312ec2"), "默认工作区",
            options.WorkspaceRoot, true)]));

    public WorkspaceEdit Workspaces()
    {
        lock (gate) return WorkspaceView(Read());
    }

    internal static string UserDirectory => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    internal static string NormalizeDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException();
        var input = directory.Trim();
        if (input == "~") input = UserDirectory;
        else if (input.StartsWith("~/") || OperatingSystem.IsWindows() && input.StartsWith("~\\"))
            input = Path.Combine(UserDirectory, input[2..]);
        if (Path.IsPathRooted(input) && !Path.IsPathFullyQualified(input)) throw new ArgumentException();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input, UserDirectory));
        _ = new WorkspaceTools(root);
        return root;
    }

    public Workspace AddWorkspace(string? directory, bool enable)
    {
        var root = NormalizeDirectory(directory);
        lock (gate)
        {
            var current = Workspaces();
            if (!current.Enabled && !enable)
                throw new InvalidOperationException();
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var existing = current.Items.FirstOrDefault(item =>
                string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.Root, environment.ContentRootPath)),
                    root, comparison));
            if (existing is { Active: false }) throw new InvalidOperationException();
            var workspace = existing ?? new Workspace(Guid.NewGuid(), DefaultWorkspaceName(root), root, true);
            if (existing is not null) _ = BuildWorkspace(existing);
            if (existing is null || !current.Enabled)
                SaveWorkspaces(new WorkspaceEdit(true, existing is null ? [.. current.Items, workspace] : current.Items));
            return workspace;
        }
    }

    public void SaveWorkspaces(WorkspaceEdit edit)
    {
        lock (gate)
        {
            if (edit.Items is null || edit.Items.Any(item => item is null || item.Id == Guid.Empty ||
                string.IsNullOrWhiteSpace(item.Root)) ||
                edit.Items.Select(item => item.Id).Distinct().Count() != edit.Items.Length)
                throw new ArgumentException();
            var current = Read();
            var original = WorkspaceView(current).Items.ToDictionary(item => item.Id);
            if (original.Keys.Except(edit.Items.Select(item => item.Id)).Any())
                throw new ArgumentException("请停用已有工作区。");
            var items = edit.Items.Select(item => original.TryGetValue(item.Id, out var previous)
                ? item with { Active = previous.Active, Name = string.IsNullOrWhiteSpace(item.Name)
                    ? previous.Name : item.Name.Trim() }
                : NormalizeNewWorkspace(item))
                .ToArray();
            foreach (var item in items)
            {
                if (original.TryGetValue(item.Id, out var previous) && previous.Root != item.Root)
                    throw new ArgumentException("请新增工作区来绑定不同目录。");
                if (edit.Enabled && item.Active) _ = BuildWorkspace(item);
            }
            Persist(current with { WorkspaceEnabled = edit.Enabled, Workspaces = items });
        }
    }

    private static Workspace NormalizeNewWorkspace(Workspace item)
    {
        var root = NormalizeDirectory(item.Root);
        var name = string.IsNullOrWhiteSpace(item.Name) ? DefaultWorkspaceName(root) : item.Name.Trim();
        return item with { Root = root, Name = name, Active = true };
    }

    private static string DefaultWorkspaceName(string root) =>
        Path.GetFileName(root) is { Length: > 0 } name ? name : root;

    public IReadOnlyList<AgentTool> ResolveWorkspace(Guid id)
    {
        var root = WorkspaceRoot(id);
        return root is null ? [] : new WorkspaceTools(root).Create().ToArray();
    }

    internal string? WorkspaceRoot(Guid id)
    {
        var view = Workspaces();
        var item = view.Enabled ? view.Items.FirstOrDefault(item => item.Id == id && item.Active) : null;
        if (item is null) return null;
        try { return NormalizeDirectory(Path.GetFullPath(item.Root, environment.ContentRootPath)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        { return null; }
    }
    public bool IsWorkspaceAvailable(Guid id) => WorkspaceRoot(id) is not null;
    public string? WorkspaceIdentity(Guid id) => WorkspaceRoot(id) is { } root
        ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root))) : null;

    public ProjectRules? ResolveWorkspaceRules(Guid id)
    {
        var root = WorkspaceRoot(id);
        if (root is null) return null;
        var source = Path.Combine(root, "AGENTS.md");
        var file = new FileInfo(source);
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        using var stream = file.OpenRead();
        using var reader = new StreamReader(stream);
        var buffer = new char[32001];
        var count = reader.ReadBlock(buffer);
        if (count == buffer.Length)
            throw new InvalidOperationException("AGENTS.md exceeds 32000 characters.");
        var rules = new string(buffer, 0, count).Trim();
        return rules.Length == 0 ? null : new(source, rules);
    }

    public AgentToolDefinition[] WorkspaceInventory()
    {
        var view = Workspaces();
        return view.Enabled ? view.Items.Where(item => item.Active).SelectMany(AvailableTools)
            .Select(tool => tool.Definition).DistinctBy(tool => tool.Name).ToArray() : [];
    }

    private AgentTool[] AvailableTools(Workspace item)
    {
        try { return BuildWorkspace(item); }
        catch (InvalidOperationException) { return []; }
    }

    private AgentTool[] BuildWorkspace(Workspace item) =>
        new WorkspaceTools(Path.GetFullPath(item.Root, environment.ContentRootPath)).Create().ToArray();

    private Options Read()
    {
        if (File.Exists(path))
            return JsonSerializer.Deserialize<Options>(protector.Unprotect(File.ReadAllText(path)))!;

        var tools = agentOptions.CurrentValue.Tools;
        return new(tools.Research.BraveApiKey, tools.Research.AllowedHosts, tools.Coding.WorkspaceRoot);
    }

    public AgentTool[] Build() => Build(Read());

    public object View()
    {
        lock (gate) return PublicView(Read());
    }

    private static object PublicView(Options options) => new
    {
        hasBraveKey = !string.IsNullOrWhiteSpace(options.BraveApiKey),
        options.AllowedHosts
    };

    public object Save(ResearchEdit options, AgentRuntime runtime)
    {
        lock (gate)
        {
            if (options.AllowedHosts is null ||
                options.AllowedHosts.Any(host => string.IsNullOrWhiteSpace(host) || Uri.CheckHostName(host) != UriHostNameType.Dns))
                throw new ArgumentException();
            var current = Read();
            var next = current with
            {
                AllowedHosts = options.AllowedHosts,
                BraveApiKey = options.ClearBraveKey ? null :
                    string.IsNullOrWhiteSpace(options.BraveApiKey) ? current.BraveApiKey : options.BraveApiKey.Trim(),
                ClearBraveKey = false
            };
            var tools = Build(next);
            Persist(next);
            runtime.SetTools(tools);
            return PublicView(next);
        }
    }

    private void Persist(Options next)
    {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ServerConstants.TemporaryFileSuffix;
            try
            {
                File.WriteAllText(temporary, protector.Protect(JsonSerializer.Serialize(next)));
                File.Move(temporary, path, overwrite: true);
            }
            finally { File.Delete(temporary); }
    }

    private AgentTool[] Build(Options options)
    {
        AgentTool[] tools = [AgentTool.UtcTime, UserInput.Tool, .. WebTools.Create(http, options.BraveApiKey, options.AllowedHosts),
            .. extensions.Where(tool =>
                !tool.Definition.Name.StartsWith(WorkspaceTools.ToolPrefix, StringComparison.Ordinal) &&
                !McpConnection.IsManagedTool(tool.Definition.Name))];
        return tools.ToDictionary(tool => tool.Definition.Name, StringComparer.Ordinal).Values.ToArray();
    }
}

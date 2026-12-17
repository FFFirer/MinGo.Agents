using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MinGo.Agents.Harness;
using MinGo.Agents.Skills;

internal record ManagedSkill(string Id, string Name, string Source, string Description, string? Digest,
    string Status, string? ErrorCode, bool RequiresWorkspace, IReadOnlyList<string> RequiredTools,
    bool CanEnable, bool CanRemove, string? LibraryId = null, string? LibraryName = null, string? RelativePath = null, string? RegistryRevision = null);

internal sealed record ManagedSkillDetail : ManagedSkill
{
    internal ManagedSkillDetail(ManagedSkill skill, string? text, string? allowedTools, string? compatibility) : base(skill)
    {
        Text = text;
        AllowedTools = allowedTools;
        Compatibility = compatibility;
    }

    public string? Text { get; }
    public string? AllowedTools { get; }
    public string? Compatibility { get; }
}

internal sealed class SkillManagementException(int status, string code) : Exception(code)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

internal sealed class SkillSettings : ISkillSource
{
    private const string ApplicationSource = "application";
    private const string ProjectSource = "project";
    private static readonly InlineSkill MeetingNotes = new("meeting-notes", "将会议记录整理成摘要、决议和行动项。",
        "把要点整理为「会议摘要」「决议」「行动项」三节。行动项按任务、负责人和截止日期记录。"
        + "缺失的负责人或截止日期写为「待确认」，不要编造人名、日期或决议。");
    private readonly object gate = new();
    private readonly ToolSettings tools;
    private readonly RegistryPackages packages;
    private readonly InlineSkillSource? builtIn;
    private readonly string data;
    private readonly string path;
    private readonly Library application;
    private readonly AgentOptions.SkillLibraryOptions[] mounts;
    private readonly Dictionary<string, SkillDiscoveryResult> mountIndexes = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> mountScanLocks = new(StringComparer.Ordinal);
    internal sealed record LibraryDiagnostic(string Id, string Name, string? ErrorCode, string? Limit);

    internal bool Enabled { get; }

    private sealed record Library(string Root, string Source, string Scope)
    {
        public SkillDirectory Directory { get; } = new(Root);
        public bool Project => Source == ProjectSource;
        public string Id(string name) => Source + ":" + Hash(Scope + "\n" + name);
    }

    public SkillSettings(IWebHostEnvironment environment, IOptions<AgentOptions> options, ToolSettings tools, RegistryPackages packages)
    {
        this.tools = tools;
        this.packages = packages;
        Enabled = options.Value.SkillsEnabled;
        builtIn = options.Value.EnableMeetingNotesSkill ? new([MeetingNotes]) : null;
        data = Path.Combine(environment.ContentRootPath, ServerConstants.DataDirectory);
        path = Path.Combine(data, "skills.settings.json");
        application = new(Path.Combine(data, "skills"), ApplicationSource, "server");
        mounts = options.Value.SkillLibraries;
        CleanupAbandonedWrites();
    }

    private sealed record Mount(AgentOptions.SkillLibraryOptions Config, string Root, string Scope, SkillDiscovery Discovery)
    {
        public string Key => Scope + "\n" + Config.Id + "\n" + Root;
        public string Id(string relative) => "mounted:" + Hash(JsonSerializer.Serialize(new[] { Scope, Config.Id, OperatingSystem.IsWindows() ? Root.ToUpperInvariant() : Root, relative }));
        public bool Project => Config.Scope.Equals("workspace", StringComparison.OrdinalIgnoreCase);
    }

    private IEnumerable<Mount> Mounts(Guid? workspace)
    {
        foreach (var config in mounts)
        {
            var project = config.Scope.Equals("workspace", StringComparison.OrdinalIgnoreCase);
            if (mounts.Count(other => other.Id == config.Id && other.Scope.Equals(config.Scope, StringComparison.OrdinalIgnoreCase)) != 1) continue;
            if ((!project && !config.Scope.Equals("application", StringComparison.OrdinalIgnoreCase)) || project != workspace.HasValue || string.IsNullOrWhiteSpace(config.Id) || string.IsNullOrWhiteSpace(config.Root) || !Enum.TryParse<SkillDiscoveryMode>(config.Mode, true, out var mode) || !Enum.IsDefined(mode)) continue;
            string root;
            try
            {
                if (project)
                {
                    var baseRoot = tools.WorkspaceRoot(workspace!.Value);
                    if (baseRoot is null || Path.IsPathRooted(config.Root) || config.Root.Split(['/', '\\']).Any(p => p is ".." or "")) continue;
                    root = Path.GetFullPath(Path.Combine(baseRoot, config.Root));
                }
                else { if (!Path.IsPathFullyQualified(config.Root)) continue; root = Path.GetFullPath(config.Root); }
                root = Path.TrimEndingDirectorySeparator(root);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            yield return new(config, root, project ? workspace!.Value.ToString("N") : "application", new(root, mode));
        }
    }

    private SkillDiscoveryResult Index(Mount mount)
    {
        return mountIndexes.TryGetValue(mount.Key, out var result) ? result : new([], "skill_read_failed");
    }

    internal IReadOnlyList<LibraryDiagnostic> Libraries(Guid? workspace, bool refresh)
    {
        var scope = workspace?.ToString("N") ?? "application";
        lock (mountScanLocks.GetOrAdd(scope, _ => new object()))
        {
        var selected = Mounts(workspace).ToArray();
        lock (gate)
        {
            var keys = selected.Select(m => m.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var key in mountIndexes.Keys.Where(k => k.StartsWith(scope + "\n", StringComparison.Ordinal) && !keys.Contains(k)).ToArray())
                mountIndexes.Remove(key);
        }
        foreach (var mount in selected)
        {
            bool needed;
            lock (gate) needed = refresh || !mountIndexes.ContainsKey(mount.Key);
            if (!needed) continue;
            var scanned = mount.Discovery.Scan();
            var result = scanned with { Candidates = scanned.Candidates.Select(c => new SkillCandidate(c.RelativePath, new SkillFile(c.File.Name, null, null, null))).ToArray() };
            lock (gate) { if (refresh || !mountIndexes.ContainsKey(mount.Key)) mountIndexes[mount.Key] = result; }
        }
        lock (gate)
        {
            var diagnostics = selected.Select(m => { var result = Index(m); return new LibraryDiagnostic(m.Config.Id, m.Config.Name, result.ErrorCode, result.Limit); }).ToList();
            diagnostics.AddRange(mounts.Where(c => c.Scope.Equals(workspace is null ? "application" : "workspace", StringComparison.OrdinalIgnoreCase) && !selected.Any(m => ReferenceEquals(m.Config, c)))
                .Select(c => new LibraryDiagnostic(c.Id, c.Name, "skill_invalid_library", null)));
            return diagnostics;
        }
        }
    }

    private IEnumerable<(Mount Mount, SkillCandidate Candidate)> Mounted(Guid? workspace) => Mounts(workspace)
        .SelectMany(m => Index(m).Candidates.Select(c => (m, c)));

    private (Mount Mount, SkillCandidate Candidate)? FindMounted(Guid? workspace, string id) =>
        Mounted(workspace).Where(x => x.Mount.Id(x.Candidate.RelativePath) == id).Cast<(Mount, SkillCandidate)?>().FirstOrDefault();

    private static ManagedSkill ManageMounted(Mount mount, SkillCandidate candidate, SkillFile file, Dictionary<string, string> approved)
    {
        var id = mount.Id(candidate.RelativePath);
        var document = file.Document;
        var status = document is null ? "invalid" : !approved.TryGetValue(id, out var digest) ? "disabled" : digest == document.Digest ? "enabled" : "changed";
        return new(id, file.Name, "mounted", document?.Description ?? "", file.Digest, status, file.ErrorCode,
            mount.Project || document?.RequiresWorkspace == true, document?.RequiredTools ?? [], document is not null, false,
            mount.Config.Id, mount.Config.Name, candidate.RelativePath);
    }

    private static SkillDescriptor DescribeMounted(Mount mount, SkillCandidate candidate, SkillDocument document) =>
        new(mount.Id(candidate.RelativePath), document.Name, "mounted", document.Description, document.Digest)
        { RequiresWorkspace = mount.Project || document.RequiresWorkspace, RequiredTools = document.RequiredTools,
          LibraryId = mount.Config.Id, LibraryName = mount.Config.Name, RelativePath = candidate.RelativePath };

    private Library? Project(Guid? workspace) => workspace is { } id && tools.WorkspaceRoot(id) is { } root
        ? new(Path.Combine(root, ".agents", "skills"), ProjectSource,
            id.ToString("N") + ":" + (OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root)) : null;

    private Library ForManagement(Guid? workspace) => workspace is null ? application : Project(workspace) ?? throw Missing();

    public IReadOnlyList<SkillDescriptor> List(AgentSession session)
    {
        if (!Enabled || session.Remote is not null) return [];
        Libraries(null, false);
        if (session.WorkspaceId is not null) Libraries(session.WorkspaceId, false);
        lock (gate)
        {
            var results = new List<SkillDescriptor>(builtIn?.List(session) ?? []);
            results.AddRange(SafePackages().Where(p => p.Enabled).Select(RegistryPackages.Snapshot).Where(s => s is not null).Select(s => s!.Descriptor));
            var approved = ReadApprovals();
            AddAvailable(application, approved, results);
            if (Project(session.WorkspaceId) is { } project) AddAvailable(project, approved, results);
            foreach (var (mount, candidate) in Mounted(null).Concat(session.WorkspaceId is null ? [] : Mounted(session.WorkspaceId)))
            {
                var id = mount.Id(candidate.RelativePath);
                if (approved.TryGetValue(id, out var digest) && mount.Discovery.Read(candidate.RelativePath).Document is { } document && document.Digest == digest)
                    results.Add(DescribeMounted(mount, candidate, document));
            }
            return results;
        }
    }

    private static void AddAvailable(Library library, Dictionary<string, string> approved, List<SkillDescriptor> results)
    {
        foreach (var name in SessionNames(library))
        {
            var id = library.Id(name);
            if (!approved.TryGetValue(id, out var digest)) continue;
            if (library.Directory.Read(name).Document is { } document && document.Digest == digest)
                results.Add(Describe(library, id, document));
        }
    }

    public SkillSnapshot? Resolve(AgentSession session, SkillSelection selection)
    {
        if (!Enabled || session.Remote is not null) return null;
        if (selection.Id.StartsWith("inline:", StringComparison.Ordinal)) return builtIn?.Resolve(session, selection);
        if (selection.Id.StartsWith("registry:", StringComparison.Ordinal)) return packages.Resolve(selection.Id[9..], selection.Digest);
        Libraries(null, false);
        if (session.WorkspaceId is not null) Libraries(session.WorkspaceId, false);
        lock (gate)
        {
            var approved = ReadApprovals();
            if (!approved.TryGetValue(selection.Id, out var digest) || digest != selection.Digest) return null;
            if (selection.Id.StartsWith("mounted:", StringComparison.Ordinal))
            {
                var found = FindMounted(null, selection.Id) ?? (session.WorkspaceId is null ? null : FindMounted(session.WorkspaceId, selection.Id));
                if (found is not { } item || item.Mount.Discovery.Read(item.Candidate.RelativePath).Document is not { } mounted || mounted.Digest != digest) return null;
                return new(DescribeMounted(item.Mount, item.Candidate, mounted), mounted.Text);
            }
            var library = SelectionLibrary(session, selection.Id);
            if (library is null || ReadSessionDocument(library, selection.Id) is not { } document || document.Digest != digest)
                return null;
            return new(Describe(library, selection.Id, document), document.Text);
        }
    }

    internal bool HasUnapprovedVersion(AgentSession session, string id)
    {
        if (!Enabled) return false;
        Libraries(null, false);
        if (session.WorkspaceId is not null) Libraries(session.WorkspaceId, false);
        lock (gate)
        {
            if (id.StartsWith("mounted:", StringComparison.Ordinal))
            {
                var item = FindMounted(null, id) ?? (session.WorkspaceId is null ? null : FindMounted(session.WorkspaceId, id));
                return item is { } found && ReadApprovals().TryGetValue(id, out var value) && found.Mount.Discovery.Read(found.Candidate.RelativePath).Document is { } changedDocument && changedDocument.Digest != value;
            }
            return ReadApprovals().TryGetValue(id, out var approved)
                && SelectionLibrary(session, id) is { } library
                && ReadSessionDocument(library, id) is { } document
                && document.Digest != approved;
        }
    }

    private Library? SelectionLibrary(AgentSession session, string id) =>
        id.StartsWith("project:", StringComparison.Ordinal) ? Project(session.WorkspaceId) : application;

    private static SkillDocument? ReadSessionDocument(Library library, string id)
    {
        var name = SessionNames(library).FirstOrDefault(name => library.Id(name) == id);
        return name is null ? null : library.Directory.Read(name).Document;
    }

    internal IReadOnlyList<ManagedSkill> List(Guid? workspace)
    {
        Libraries(workspace, false);
        lock (gate)
        {
            var library = ForManagement(workspace);
            var approved = ReadApprovals();
            var files = library.Directory.Names().Select(name => Manage(library, library.Directory.Read(name), approved));
            var mounted = Mounted(workspace).Select(x => ManageMounted(x.Mount, x.Candidate, x.Mount.Discovery.Read(x.Candidate.RelativePath), approved));
            return workspace is null ? InlineList().Select(ManageInline).Concat(files).Concat(mounted).Concat(SafePackages().Select(ManagePackage)).ToArray() : files.Concat(mounted).ToArray();
        }
    }

    internal ManagedSkillDetail Get(Guid? workspace, string id)
    {
        Libraries(workspace, false);
        lock (gate)
        {
            if (workspace is null && id.StartsWith("registry:", StringComparison.Ordinal))
            {
                var package = packages.ListPackages().FirstOrDefault(p => "registry:" + p.Id == id) ?? throw Missing();
                var snapshot = RegistryPackages.Snapshot(package);
                return new(ManagePackage(package), snapshot?.Text, null, null);
            }
            if (id.StartsWith("mounted:", StringComparison.Ordinal))
            {
                var item = FindMounted(workspace, id) ?? throw Missing();
                var file = item.Mount.Discovery.Read(item.Candidate.RelativePath);
                return new(ManageMounted(item.Mount, item.Candidate, file, ReadApprovals()), file.Document?.Text, file.Document?.AllowedTools, file.Document?.Compatibility);
            }
            if (workspace is null && InlineList().FirstOrDefault(item => item.Id == id) is { } descriptor)
                return new(ManageInline(descriptor), MeetingNotes.Text, null, null);
            var library = ForManagement(workspace);
            return Detail(library, Find(library, id), ReadApprovals());
        }
    }

    internal ManagedSkill SetState(Guid? workspace, string id, bool enabled, string digest, string? revision = null)
    {
        Libraries(workspace, false);
        lock (gate)
        {
            if (workspace is null && id.StartsWith("registry:", StringComparison.Ordinal)) return ManagePackage(packages.SetEnabled(id[9..], digest, enabled, revision));
            if (id.StartsWith("mounted:", StringComparison.Ordinal))
            {
                var item = FindMounted(workspace, id) ?? throw Missing();
                var mountedFile = item.Mount.Discovery.Read(item.Candidate.RelativePath);
                RequireVersion(mountedFile, digest);
                if (enabled && mountedFile.Document is null) throw new SkillManagementException(422, mountedFile.ErrorCode ?? "skill_invalid_format");
                var approvals = ReadApprovals();
                if (enabled) approvals[id] = digest; else approvals.Remove(id);
                SaveApprovals(approvals);
                return ManageMounted(item.Mount, item.Candidate, mountedFile, approvals);
            }
            if (workspace is null && InlineList().Any(item => item.Id == id)) throw ReadOnly();
            var library = ForManagement(workspace);
            var file = Find(library, id);
            RequireVersion(file, digest);
            if (enabled && file.Document is null) throw new SkillManagementException(422, file.ErrorCode ?? "skill_invalid_format");
            var approved = ReadApprovals();
            if (enabled) approved[id] = digest;
            else approved.Remove(id);
            SaveApprovals(approved);
            return Manage(library, file, approved);
        }
    }

    internal ManagedSkillDetail Import(ReadOnlySpan<byte> bytes)
    {
        var document = SkillDocument.Parse(bytes);
        if (OperatingSystem.IsWindows() && IsWindowsDeviceName(document.Name))
            throw new SkillManagementException(400, "skill_invalid_name");
        lock (gate)
        {
            var names = application.Directory.Names();
            var directory = Path.Combine(application.Root, document.Name);
            if (names.Any(name => name.Equals(document.Name, StringComparison.OrdinalIgnoreCase)))
                throw new SkillManagementException(409, "skill_name_conflict");
            if (names.Count == SkillDirectory.MaxCandidates) throw new SkillManagementException(422, "skill_catalog_limit");
            EnsureDirectory(application.Root);
            var approved = ReadApprovals();
            if (approved.Remove(application.Id(document.Name))) SaveApprovals(approved);

            var temporary = TemporaryPath();
            var staged = Path.Combine(temporary, SkillDirectory.FileName);
            EnsureDirectory(temporary);
            try
            {
                WriteFile(staged, bytes);
                if (Directory.Exists(directory) || File.Exists(directory)) throw new SkillManagementException(409, "skill_name_conflict");
                Directory.Move(temporary, directory);
                return Detail(application, new(document.Name, document.Digest, document, null), approved);
            }
            finally
            {
                if (Directory.Exists(temporary))
                {
                    File.Delete(staged);
                    RemoveEmptyDirectory(temporary);
                }
            }
        }
    }

    internal void Remove(string id, string digest)
    {
        Libraries(null, false);
        lock (gate)
        {
            if (id.StartsWith("mounted:", StringComparison.Ordinal))
            {
                if (FindMounted(null, id) is null) throw Missing();
                throw ReadOnly();
            }
            if (InlineList().Any(item => item.Id == id)) throw ReadOnly();
            var file = Find(application, id);
            RequireVersion(file, digest);
            var approved = ReadApprovals();
            if (approved.Remove(id)) SaveApprovals(approved);
            var directory = Path.Combine(application.Root, file.Name);
            if (!SkillDirectory.IsPlainDirectory(directory)) throw Missing();
            File.Delete(Path.Combine(directory, SkillDirectory.FileName));
            RemoveEmptyDirectory(directory);
        }
    }

    private static void RemoveEmptyDirectory(string directory)
    {
        // The application library accepts unmanaged content on disk. Remove only SKILL.md and an empty parent.
        try { Directory.Delete(directory); }
        catch (IOException) { }
    }

    private static SkillFile Find(Library library, string id)
    {
        var name = library.Directory.Names().FirstOrDefault(name => library.Id(name) == id) ?? throw Missing();
        return library.Directory.Read(name);
    }

    private static IReadOnlyList<string> SessionNames(Library library)
    {
        try { return library.Directory.Names(); }
        catch (SkillDocumentException) { return []; }
    }

    private static void RequireVersion(SkillFile file, string digest)
    {
        if (file.ErrorCode == "skill_file_missing") throw Missing();
        if (file.Digest != digest) throw new SkillManagementException(409, "skill_version_changed");
    }

    private static SkillDescriptor Describe(Library library, string id, SkillDocument document) =>
        new(id, document.Name, library.Source, document.Description, document.Digest)
        {
            RequiresWorkspace = library.Project || document.RequiresWorkspace,
            RequiredTools = document.RequiredTools
        };

    private static ManagedSkillDetail Detail(Library library, SkillFile file, Dictionary<string, string> approved) =>
        new(Manage(library, file, approved), file.Document?.Text, file.Document?.AllowedTools, file.Document?.Compatibility);

    private static ManagedSkill Manage(Library library, SkillFile file, Dictionary<string, string> approved)
    {
        var id = library.Id(file.Name);
        var document = file.Document;
        var status = document is null ? "invalid" : !approved.TryGetValue(id, out var digest) ? "disabled" :
            digest == document.Digest ? "enabled" : "changed";
        return new(id, file.Name, library.Source, document?.Description ?? "", file.Digest, status, file.ErrorCode,
            library.Project || document?.RequiresWorkspace == true, document?.RequiredTools ?? [], document is not null,
            !library.Project && file.Digest is not null);
    }

    private IReadOnlyList<SkillDescriptor> InlineList() => builtIn?.Descriptors ?? [];

    private static ManagedSkill ManageInline(SkillDescriptor descriptor) =>
        new(descriptor.Id, descriptor.Name, descriptor.Source, descriptor.Description, descriptor.Digest,
            "enabled", null, descriptor.RequiresWorkspace, descriptor.RequiredTools, false, false);

    private static ManagedSkill ManagePackage(RegistryPackage package)
    {
        var snapshot = RegistryPackages.Snapshot(package);
        var version = package.Versions.FirstOrDefault(v => v.Digest == package.ActiveDigest && (package.ActiveVersion is null || v.Version == package.ActiveVersion));
        return new("registry:" + package.Id, version?.Name ?? package.Id, "registry", version?.Description ?? "", package.ActiveDigest,
            snapshot is null ? "invalid" : package.Enabled ? "enabled" : "disabled", snapshot is null ? "registry_package_changed" : null,
            snapshot?.Descriptor.RequiresWorkspace ?? false, snapshot?.Descriptor.RequiredTools ?? [], snapshot is not null, false, RegistryRevision: package.Revision);
    }

    private IReadOnlyList<RegistryPackage> SafePackages()
    {
        try { return packages.ListPackages(); }
        catch (Exception error) when (error is SkillManagementException or SkillDocumentException or IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private Dictionary<string, string> ReadApprovals()
    {
        if (!SkillDirectory.IsPlainDirectory(data) || !File.Exists(path)) return new(StringComparer.Ordinal);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new SkillDocumentException("skill_unsafe_path");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(path)) ?? new(StringComparer.Ordinal);
    }

    private void SaveApprovals(Dictionary<string, string> approvals)
    {
        EnsureDirectory(data);
        var temporary = TemporaryPath();
        try
        {
            WriteFile(temporary, JsonSerializer.SerializeToUtf8Bytes(approvals));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private string TemporaryPath() => Path.Combine(data, $"skills-{Guid.NewGuid():N}{ServerConstants.TemporaryFileSuffix}");

    private void CleanupAbandonedWrites()
    {
        try
        {
            if (!SkillDirectory.IsPlainDirectory(data)) return;
            foreach (var entry in Directory.EnumerateFileSystemEntries(data, "skills-*.tmp"))
            {
                var name = Path.GetFileNameWithoutExtension(entry);
                if (!Guid.TryParseExact(name.AsSpan(7), "N", out _)) continue;
                try
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attributes & FileAttributes.Directory) == 0) File.Delete(entry);
                    else
                    {
                        File.Delete(Path.Combine(entry, SkillDirectory.FileName));
                        RemoveEmptyDirectory(entry);
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is SkillDocumentException or IOException or UnauthorizedAccessException) { }
    }

    private static bool IsWindowsDeviceName(string name) => name is "aux" or "con" or "nul" or "prn" ||
        name.Length == 4 && (name.StartsWith("com", StringComparison.Ordinal) || name.StartsWith("lpt", StringComparison.Ordinal)) &&
        name[3] is >= '1' and <= '9';

    private static void EnsureDirectory(string directory)
    {
        if (SkillDirectory.IsPlainDirectory(directory)) return;
        Directory.CreateDirectory(directory);
        if (!SkillDirectory.IsPlainDirectory(directory)) throw new SkillDocumentException("skill_unsafe_path");
    }

    private static void WriteFile(string path, ReadOnlySpan<byte> bytes)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static SkillManagementException Missing() => new(404, "skill_not_found");
    private static SkillManagementException ReadOnly() => new(403, "skill_read_only");
}

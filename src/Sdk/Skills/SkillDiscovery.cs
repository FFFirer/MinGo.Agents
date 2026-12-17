namespace MinGo.Agents.Skills;

public enum SkillDiscoveryMode { Single, Flat, Recursive }
public sealed record SkillCandidate(string RelativePath, SkillFile File);
public sealed record SkillDiscoveryResult(IReadOnlyList<SkillCandidate> Candidates, string? ErrorCode = null, string? Limit = null);

/// <summary>Discovers local skills with bounded traversal; a failed scan never publishes partial results.</summary>
public sealed class SkillDiscovery(string directory, SkillDiscoveryMode mode, int maxDepth = 6, int maxEntries = 5000, int maxCandidates = 500)
{
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase) { ".git", ".hg", ".svn", "node_modules", "bin", "obj" };
    private readonly string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    public SkillFile Read(string relativePath)
    {
        var parts = relativePath == "." ? Array.Empty<string>() : relativePath.Split('/');
        if (parts.Any(p => p is "" or "." or ".." || p.Contains('\\') || Path.IsPathRooted(p)))
            return new(relativePath, null, null, "skill_unsafe_path");
        var path = parts.Aggregate(root, Path.Combine);
        var name = Path.GetFileName(path);
        try
        {
            if (!SkillDirectory.IsPlainDirectory(root) || !SkillDirectory.IsPlainDirectory(path))
                return new(name, null, null, "skill_file_missing");
            var parent = Directory.GetParent(path)?.FullName;
            return parent is null ? new(name, null, null, "skill_unsafe_path") : new SkillDirectory(parent).Read(name);
        }
        catch (SkillDocumentException error) { return new(name, null, null, error.Code); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return new(name, null, null, "skill_read_failed"); }
    }

    public SkillDiscoveryResult Scan()
    {
        if (maxDepth < 0 || maxEntries < 1 || maxCandidates < 1) throw new ArgumentOutOfRangeException(nameof(maxEntries));
        var candidates = new List<SkillCandidate>();
        var entries = 0;
        try
        {
            if (!SkillDirectory.IsPlainDirectory(root)) return new([], "skill_read_failed");
            void Visit(string path, string relative, int depth)
            {
                if (!SkillDirectory.IsPlainDirectory(path)) throw new SkillDocumentException("skill_unsafe_path");
                var items = Directory.EnumerateFileSystemEntries(path).Take(Math.Max(0, maxEntries - entries) + 1).OrderBy(x => Path.GetFileName(x), StringComparer.Ordinal).ToArray();
                foreach (var item in items)
                    if (++entries > maxEntries) throw new LimitException("entries");
                if ((mode == SkillDiscoveryMode.Single || depth > 0) && items.Any(x => Path.GetFileName(x) == SkillDirectory.FileName))
                {
                    if (candidates.Count >= maxCandidates) throw new LimitException("candidates");
                    var parent = Directory.GetParent(path)?.FullName ?? throw new SkillDocumentException("skill_unsafe_path");
                    candidates.Add(new(relative, new SkillDirectory(parent).Read(Path.GetFileName(path))));
                }
                if (mode == SkillDiscoveryMode.Single || (mode == SkillDiscoveryMode.Flat && depth >= 1)) return;
                foreach (var item in items)
                {
                    var name = Path.GetFileName(item);
                    var attributes = File.GetAttributes(item);
                    if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0 || Skipped.Contains(name)) continue;
                    if (depth >= maxDepth) throw new LimitException("depth");
                    Visit(item, relative == "." ? name : relative + "/" + name, depth + 1);
                }
            }
            Visit(root, ".", 0);
            return new(candidates.OrderBy(x => x.RelativePath, StringComparer.Ordinal).ToArray());
        }
        catch (LimitException error) { return new([], "skill_catalog_limit", error.Limit); }
        catch (SkillDocumentException error) { return new([], error.Code); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return new([], "skill_read_failed"); }
    }

    private sealed class LimitException(string limit) : Exception { public string Limit { get; } = limit; }
}

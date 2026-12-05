using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MinGo.Agents.Core;
using static MinGo.Agents.Core.AgentToolFactory;

namespace MinGo.Agents.Tools;

public sealed class WorkspaceTools
{
    private const int MaxFileBytes = 128_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string root;
    private static readonly SemaphoreSlim Edits = new(1);

    public WorkspaceTools(string root)
    {
        this.root = Path.TrimEndingDirectorySeparator(root);
        for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("The coding workspace must be an existing directory without symbolic links.");
    }

    public static IReadOnlyList<AgentToolDefinition> Definitions { get; } = Array.AsReadOnly(
        Create(() => throw new InvalidOperationException("A workspace must be bound."))
            .Select(tool => tool.Definition).ToArray());

    public IEnumerable<AgentTool> Create() => Create(() => this);

    private static IEnumerable<AgentTool> Create(Func<WorkspaceTools> workspace)
    {
        yield return Tool("workspace_list", "List names in a workspace directory. Use . for its root.",
            (args, ct) =>
            {
                var bound = workspace();
                return ValueTask.FromResult(JsonSerializer.Serialize(
                    Entries(bound.Resolve(Arg(args, "path"))).Take(200).Select(path => new
                    {
                        path = Path.GetRelativePath(bound.root, path), directory = Directory.Exists(path)
                    })));
            }, "path");
        yield return Tool("workspace_read", "Read a small UTF-8 file and get its revision hash.",
            async (args, ct) =>
            {
                var path = Arg(args, "path");
                var bytes = await ReadAsync(workspace().Resolve(path), ct);
                return JsonSerializer.Serialize(new { path, revision = Revision(bytes), text = Decode(bytes) });
            }, "path");
        yield return Tool("workspace_search", "Search small UTF-8 files for literal text. Use . for the workspace root.",
            (args, ct) => workspace().SearchAsync(args, ct), "path", "query");
        yield return Tool("workspace_edit", "Replace one exact occurrence in an existing UTF-8 file. Use the revision from workspace_read.",
            (args, ct) => workspace().EditAsync(args, ct), "path", "revision", "before", "after");
        yield return Tool("workspace_check",
            "Choose dotnet-build or dotnet-test with a relative project/solution path, or npm-build or npm-test with a relative directory containing package.json (use . for the root).",
            (args, ct) => workspace().RunCheckAsync(args, ct), "kind", "path");
    }

    private ValueTask<string> RunCheckAsync(JsonElement args, CancellationToken ct)
    {
        var target = Resolve(Arg(args, "path"));
        var kind = Arg(args, "kind");
        if (kind is "dotnet-build" or "dotnet-test")
        {
            var extension = Path.GetExtension(target).ToLowerInvariant();
            if (!File.Exists(target) || extension is not (".csproj" or ".fsproj" or ".vbproj" or ".sln" or ".slnx"))
                throw new ArgumentException();
            return CheckAsync("dotnet", [kind == "dotnet-build" ? "build" : "test", target], root, ct);
        }
        if (kind is "npm-build" or "npm-test" && Directory.Exists(target))
        {
            var manifest = Resolve(Path.Combine(Path.GetRelativePath(root, target), "package.json"));
            if (!File.Exists(manifest)) throw new ArgumentException();
            return CheckAsync(OperatingSystem.IsWindows() ? "node.exe" : "npm",
                NpmArguments(kind), target, ct);
        }
        throw new ArgumentException();
    }

    private static string[] NpmArguments(string kind)
    {
        string[] arguments = ["run", kind == "npm-build" ? "build" : "test"];
        if (!OperatingSystem.IsWindows()) return arguments;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(directory)) continue;
            var cli = Path.Combine(directory, "node_modules", "npm", "bin", "npm-cli.js");
            if (File.Exists(cli)) return [cli, .. arguments];
        }
        throw new InvalidOperationException("Could not find npm-cli.js on the host.");
    }

    private async ValueTask<string> SearchAsync(JsonElement args, CancellationToken ct)
    {
        var query = Arg(args, "query");
        var pending = new Queue<string>();
        pending.Enqueue(Resolve(Arg(args, "path")));
        var matches = new List<object>();
        var scanned = 0;
        while (pending.TryDequeue(out var path))
        {
            ct.ThrowIfCancellationRequested();
            if (++scanned > 2_000 || matches.Count >= 50) break;
            if (Directory.Exists(path))
            {
                foreach (var entry in Entries(path).Take(2_000 - pending.Count))
                    pending.Enqueue(entry);
                continue;
            }
            if (new FileInfo(path).Length > MaxFileBytes) continue;
            string text;
            try { text = Decode(await ReadAsync(path, ct)); }
            catch (DecoderFallbackException) { continue; }
            using var lines = new StringReader(text);
            for (var number = 1; matches.Count < 50 && lines.ReadLine() is { } line; number++)
                if (line.Contains(query, StringComparison.OrdinalIgnoreCase))
                    matches.Add(new { path = Path.GetRelativePath(root, path), line = number, text = line[..Math.Min(line.Length, 300)] });
        }
        return JsonSerializer.Serialize(new { matches, truncated = scanned > 2_000 || pending.Count > 0 || matches.Count >= 50 });
    }

    private async ValueTask<string> EditAsync(JsonElement args, CancellationToken ct)
    {
        var relative = Arg(args, "path");
        var before = Arg(args, "before");
        var after = Arg(args, "after", allowEmpty: true);
        await Edits.WaitAsync(ct);
        try
        {
            var path = Resolve(relative);
            var original = await ReadAsync(path, ct);
            if (!string.Equals(Revision(original), Arg(args, "revision"), StringComparison.Ordinal))
                throw new InvalidDataException();
            var text = Decode(original);
            var index = text.IndexOf(before, StringComparison.Ordinal);
            if (index < 0 || text.IndexOf(before, index + 1, StringComparison.Ordinal) >= 0)
                throw new InvalidDataException();
            var updated = Utf8.GetBytes(string.Concat(text.AsSpan(0, index), after, text.AsSpan(index + before.Length)));
            if (original.AsSpan().StartsWith(Encoding.UTF8.Preamble))
                updated = [.. Encoding.UTF8.Preamble, .. updated];
            if (updated.Length > MaxFileBytes) throw new InvalidDataException();
            var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".mingo-{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllBytesAsync(temporary, updated, ct);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, File.GetUnixFileMode(path));
                if (!(await ReadAsync(Resolve(relative), ct)).AsSpan().SequenceEqual(original))
                    throw new InvalidDataException();
                ct.ThrowIfCancellationRequested();
                File.Move(temporary, path, overwrite: true);
            }
            finally { File.Delete(temporary); }
            return JsonSerializer.Serialize(new { path = relative, revision = Revision(updated), before, after });
        }
        finally { Edits.Release(); }
    }

    private async ValueTask<string> CheckAsync(string executable, string[] arguments, string workingDirectory, CancellationToken ct)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        var output = CaptureAsync(process.StandardOutput, deadline.Token);
        var error = CaptureAsync(process.StandardError, deadline.Token);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token), output, error);
            return JsonSerializer.Serialize(new { exitCode = process.ExitCode, output = await output, error = await error });
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            ct.ThrowIfCancellationRequested();
            return JsonSerializer.Serialize(new { status = "timed_out" });
        }
    }

    private static async Task<string> CaptureAsync(StreamReader reader, CancellationToken ct)
    {
        var result = new StringBuilder();
        var buffer = new char[2048];
        while (await reader.ReadAsync(buffer, ct) is var count && count > 0)
            result.Append(buffer, 0, Math.Min(count, 6_000 - result.Length));
        return result.ToString();
    }

    private string Resolve(string relative)
    {
        if (Path.IsPathRooted(relative)) throw new ArgumentException();
        var path = root;
        foreach (var part in relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (!Visible(part) || part.Contains(':') || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException();
            path = Path.Combine(path, part);
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0)
                throw new ArgumentException();
        }
        return path;
    }

    private static IEnumerable<string> Entries(string directory) =>
        Directory.EnumerateFileSystemEntries(directory, "*", new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
            IgnoreInaccessible = true
        }).Where(path => Visible(Path.GetFileName(path)));

    private static bool Visible(string name) => !name.StartsWith('.') &&
        !name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) &&
        !name.Equals("bin", StringComparison.OrdinalIgnoreCase) &&
        !name.Equals("obj", StringComparison.OrdinalIgnoreCase);

    private static async Task<byte[]> ReadAsync(string path, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        var buffer = new byte[MaxFileBytes + 1];
        var count = await file.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
        if (count > MaxFileBytes) throw new InvalidDataException();
        return buffer[..count];
    }

    private static string Decode(byte[] bytes)
    {
        if (bytes.AsSpan().Contains((byte)0)) throw new DecoderFallbackException();
        var content = bytes.AsSpan();
        return Utf8.GetString(content.StartsWith(Encoding.UTF8.Preamble) ? content[Encoding.UTF8.Preamble.Length..] : content);
    }

    private static string Revision(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}

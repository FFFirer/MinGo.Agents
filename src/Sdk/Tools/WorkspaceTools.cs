using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MinGo.Agents.Core;
using static MinGo.Agents.Core.AgentToolFactory;

namespace MinGo.Agents.Tools;

public sealed class WorkspaceTools
{
    public const string ToolPrefix = "workspace_";
    public const string ListToolName = ToolPrefix + "list";
    public const string SearchToolName = ToolPrefix + "search";
    public const string ReadToolName = ToolPrefix + "read";
    public const string EditToolName = ToolPrefix + "edit";
    public const string CheckToolName = ToolPrefix + "check";
    public const string CommandToolName = ToolPrefix + "command";
    public const string CheckOutputToolName = ToolPrefix + "check_output";

    private const int WholeFileBytes = 128_000;
    private const int MaxFileBytes = 8 * 1024 * 1024;
    private const int OutputPageSize = 6_000;
    private const int MaxOutputChars = 512_000;
    private static readonly object OutputGate = new();
    private static readonly Dictionary<Guid, CheckOutput> CheckOutputs = [];
    private static readonly Queue<Guid> OutputOrder = new();

    private sealed record CheckOutput(string Root, CapturedOutput Stdout, CapturedOutput Stderr);
    private sealed record CapturedOutput(string Text, bool Discarded);

    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string root;
    private static readonly SemaphoreSlim Edits = new(1);

    public WorkspaceTools(string root)
    {
        this.root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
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
        yield return PagedTool(ListToolName, "List a directory. Use . for the root and pass nextOffset as offset to continue.",
            (args, ct) => workspace().List(args, ct), ["path"], "offset", "limit");
        yield return PagedTool(ReadToolName, "Read UTF-8 text with its revision. For large files use startLine (1-based), lineCount, and nextLine.",
            (args, ct) => workspace().ReadPageAsync(args, ct), ["path"], "startLine", "lineCount");
        yield return PagedTool(SearchToolName, "Search for literal text. Use . for the root and pass nextOffset as offset to continue.",
            (args, ct) => workspace().SearchAsync(args, ct), ["path", "query"], "offset", "limit");

        yield return Tool(EditToolName, "Replace one exact occurrence in an existing UTF-8 file. Use the revision from workspace_read.",
            (args, ct) => workspace().EditAsync(args, ct), "path", "revision", "before", "after");
        yield return Tool(CheckToolName,
            "Choose dotnet-build or dotnet-test with a relative project/solution path, or npm-build or npm-test with a relative directory containing package.json (use . for the root).",
            (args, ct) => workspace().RunCheckAsync(args, ct), "kind", "path");
        yield return Tool(CommandToolName,
            "Inspect Git in the bound repository root. Choose git-status or git-diff-stat (unstaged changes). Requires approval.",
            (args, ct) => workspace().RunCommandAsync(args, ct), "kind");
        yield return PagedTool(CheckOutputToolName,
            "Continue captured output without rerunning. Use outputId, stream (stdout or stderr), and nextOutputOffset or nextErrorOffset as offset.",
            (args, ct) => ValueTask.FromResult(workspace().ReadCheckOutput(args)), ["outputId", "stream"], "offset");
    }

    private static AgentTool PagedTool(string name, string description,
        Func<JsonElement, CancellationToken, ValueTask<string>> execute, string[] required, params string[] optional)
    {
        var properties = required.ToDictionary(key => key, _ => new { type = "string" });
        foreach (var key in optional) properties.Add(key, new { type = "integer" });
        return new(new(name, description, JsonSerializer.SerializeToElement(new
        {
            type = "object", properties, required, additionalProperties = false
        })), execute);
    }

    private static int Number(JsonElement args, string name, int fallback, int min, int max)
    {
        if (!args.TryGetProperty(name, out var value)) return fallback;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= min && number <= max)
            return number;
        throw new ArgumentException($"{name} must be an integer between {min} and {max}.");
    }

    private ValueTask<string> List(JsonElement args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var offset = Number(args, "offset", 0, 0, int.MaxValue);
        var limit = Number(args, "limit", 200, 1, 200);
        var entries = Entries(Resolve(Arg(args, "path"))).Skip(offset).Take(limit + 1)
            .Select(path => new { path = Path.GetRelativePath(root, path), directory = Directory.Exists(path) }).ToArray();
        return ValueTask.FromResult(JsonSerializer.Serialize(new
        {
            entries = entries.Take(limit), nextOffset = entries.Length > limit ? offset + (long)limit : (long?)null
        }));
    }

    private async ValueTask<string> ReadPageAsync(JsonElement args, CancellationToken ct)
    {
        var path = Arg(args, "path");
        var range = args.TryGetProperty("startLine", out _) || args.TryGetProperty("lineCount", out _);
        var startLine = Number(args, "startLine", 1, 1, int.MaxValue);
        var lineCount = Number(args, "lineCount", 100, 1, 500);
        var bytes = await ReadAsync(Resolve(path), ct, range ? MaxFileBytes : WholeFileBytes);
        var revision = Revision(bytes);
        var text = Decode(bytes);
        if (!range) return JsonSerializer.Serialize(new { path, revision, text });

        var start = 0;
        for (var line = 1; line < startLine && start < text.Length; line++)
        {
            ct.ThrowIfCancellationRequested();
            start = EndOfLine(text, start);
        }
        var end = start;
        var linesRead = 0;
        while (linesRead < lineCount && end < text.Length)
        {
            var next = EndOfLine(text, end);
            if (linesRead > 0 && next - start > 12_000) break;
            end = next;
            linesRead++;
        }
        return JsonSerializer.Serialize(new
        {
            path, revision, startLine, linesRead, text = text[start..end],
            nextLine = end < text.Length ? startLine + linesRead : (int?)null
        });
    }

    private static int EndOfLine(string text, int start)
    {
        var end = text.AsSpan(start).IndexOfAny('\r', '\n');
        if (end < 0) return text.Length;
        end += start;
        return end + (text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n' ? 2 : 1);
    }

    private async ValueTask<string> RunCheckAsync(JsonElement args, CancellationToken ct)
    {
        try { return await PrepareCheck(args, ct); }
        catch (Exception exception) when (exception is ArgumentException or FileNotFoundException or DirectoryNotFoundException)
        {
            return JsonSerializer.Serialize(new { status = "not_executed", message = exception.Message });
        }
    }

    private ValueTask<string> PrepareCheck(JsonElement args, CancellationToken ct)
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

    private ValueTask<string> RunCommandAsync(JsonElement args, CancellationToken ct)
    {
        var kind = Arg(args, "kind");
        var marker = Path.Combine(Resolve("."), ".git");
        if ((!File.Exists(marker) && !Directory.Exists(marker)) ||
            kind is not ("git-status" or "git-diff-stat"))
            return ValueTask.FromResult(JsonSerializer.Serialize(new
            {
                status = "not_executed",
                message = "Select git-status or git-diff-stat in a workspace bound to the repository root."
            }));

        _ = Resolve(".git");

        string[] arguments = kind == "git-status"
            ? ["--no-optional-locks", "-c", "core.fsmonitor=false", "status", "--short", "--ignore-submodules=all"]
            : ["--no-optional-locks", "-c", "core.fsmonitor=false", "diff", "--stat", "--no-ext-diff",
                "--no-textconv", "--ignore-submodules=all", "--"];
        return CheckAsync("git", arguments, root, ct);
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
        throw new FileNotFoundException("Could not find npm-cli.js on the host.");
    }

    private async ValueTask<string> SearchAsync(JsonElement args, CancellationToken ct)
    {
        var query = Arg(args, "query");
        var pending = new Queue<string>();
        pending.Enqueue(Resolve(Arg(args, "path")));
        var offset = Number(args, "offset", 0, 0, int.MaxValue);
        var limit = Number(args, "limit", 50, 1, 50);
        var matches = new List<object>();
        var skipped = 0;
        var oversized = 0;
        while (pending.TryDequeue(out var path))
        {
            ct.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, path);
            try
            {
                path = Resolve(relative);
                if (Directory.Exists(path))
                {
                    foreach (var entry in Entries(path)) pending.Enqueue(entry);
                    continue;
                }
                using var lines = new StringReader(Decode(await ReadAsync(path, ct)));
                for (var number = 1; lines.ReadLine() is { } line; number++)
                {
                    ct.ThrowIfCancellationRequested();
                    var index = line.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                    if (index < 0) continue;
                    if (skipped < offset)
                    {
                        skipped++;
                        continue;
                    }
                    if (matches.Count == limit)
                        return JsonSerializer.Serialize(new { matches, nextOffset = offset + (long)limit, oversized, truncated = true });

                    var excerptStart = Math.Max(0, index - 60);
                    matches.Add(new { path = relative, line = number,
                        text = line.Substring(excerptStart, Math.Min(line.Length - excerptStart, 300)) });
                }
            }
            catch (InvalidDataException) { oversized++; }
            catch (DecoderFallbackException) { }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (UnauthorizedAccessException) { }
        }
        return JsonSerializer.Serialize(new { matches, nextOffset = (long?)null, oversized, truncated = oversized > 0 });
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
        Process process;
        try { process = Process.Start(start) ?? throw new InvalidOperationException("The process did not start."); }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return JsonSerializer.Serialize(new
            {
                status = "not_executed", executable, arguments, workingDirectory, message = exception.Message
            });
        }

        using (process)
        {
            var output = CaptureAsync(process.StandardOutput, deadline.Token);
            var error = CaptureAsync(process.StandardError, deadline.Token);
            int? exitCode = null;
            try
            {
                await Task.WhenAll(process.WaitForExitAsync(deadline.Token), output, error);
                if (!deadline.IsCancellationRequested) exitCode = process.ExitCode;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            finally
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                }
            }
            ct.ThrowIfCancellationRequested();
            return CheckResult(executable, arguments, workingDirectory, exitCode, await output, await error);
        }
    }

    private string CheckResult(string executable, string[] arguments, string workingDirectory, int? exitCode,
        CapturedOutput output, CapturedOutput error)
    {
        Guid? outputId = null;
        if (output.Text.Length > OutputPageSize || error.Text.Length > OutputPageSize)
        {
            lock (OutputGate)
            {
                outputId = Guid.NewGuid();
                CheckOutputs.Add(outputId.Value, new(root, output, error));
                OutputOrder.Enqueue(outputId.Value);
                if (OutputOrder.Count > 16) CheckOutputs.Remove(OutputOrder.Dequeue());
            }
        }
        var stdout = OutputPage(output.Text, 0);
        var stderr = OutputPage(error.Text, 0);
        return JsonSerializer.Serialize(new
        {
            status = exitCode is null ? "unknown" : exitCode == 0 ? "passed" : "failed",
            executable, arguments, workingDirectory, exitCode, outputId,
            output = stdout.Text, error = stderr.Text,
            nextOutputOffset = stdout.NextOffset, nextErrorOffset = stderr.NextOffset,
            outputDiscarded = output.Discarded, errorDiscarded = error.Discarded
        });
    }

    private string ReadCheckOutput(JsonElement args)
    {
        var id = Guid.Parse(Arg(args, "outputId"));
        var stream = Arg(args, "stream");
        var offset = Number(args, "offset", 0, 0, MaxOutputChars);
        CheckOutput captured;
        lock (OutputGate)
        {
            if (!CheckOutputs.TryGetValue(id, out var entry) || entry.Root != root)
                throw new InvalidOperationException("Check output is no longer available for this workspace.");
            captured = entry;
        }
        var source = stream switch
        {
            "stdout" => captured.Stdout,
            "stderr" => captured.Stderr,
            _ => throw new ArgumentException("stream must be stdout or stderr.")
        };
        var (text, nextOffset) = OutputPage(source.Text, offset);
        return JsonSerializer.Serialize(new { outputId = id, stream, offset, text, nextOffset, discarded = source.Discarded });
    }

    private static (string Text, int? NextOffset) OutputPage(string text, int offset)
    {
        if (offset > text.Length || (offset < text.Length && char.IsLowSurrogate(text[offset])))
            throw new ArgumentException("Use the offset returned by the previous output page.");
        var end = Math.Min(offset + OutputPageSize, text.Length);
        if (end > offset && end < text.Length && char.IsHighSurrogate(text[end - 1])) end--;
        return (text[offset..end], end < text.Length ? end : null);
    }

    private static async Task<CapturedOutput> CaptureAsync(StreamReader reader, CancellationToken ct)
    {
        var result = new StringBuilder();
        var buffer = new char[2048];
        var discarded = false;
        try
        {
            while (await reader.ReadAsync(buffer, ct) is var count && count > 0)
            {
                var retained = Math.Min(count, MaxOutputChars - result.Length);
                result.Append(buffer, 0, retained);
                discarded |= retained < count;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            discarded = true;
        }
        if (result.Length > 0 && char.IsHighSurrogate(result[^1])) result.Length--;
        return new(result.ToString(), discarded);
    }

    private string Resolve(string relative)
    {
        if (Path.IsPathRooted(relative)) throw new ArgumentException();
        var path = root;
        for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("The workspace directory is unavailable or linked.");
        foreach (var part in relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == ".." || IsExcludedName(part) || part.Contains(':') || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException();
            path = Path.Combine(path, part);
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.System)) != 0)
                throw new ArgumentException();
        }
        return path;
    }

    private static IEnumerable<string> Entries(string directory) =>
        Directory.EnumerateFileSystemEntries(directory, "*", new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
            IgnoreInaccessible = true
        }).Where(path => !IsExcludedName(Path.GetFileName(path))).Order(StringComparer.Ordinal);

    private static bool IsExcludedName(string name) =>
        name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("obj", StringComparison.OrdinalIgnoreCase);

    private static async Task<byte[]> ReadAsync(string path, CancellationToken ct, int maxBytes = MaxFileBytes)
    {
        await using var file = File.OpenRead(path);
        if (file.Length > maxBytes)
            throw new InvalidDataException($"File exceeds the byte limit ({maxBytes}). Line ranges support files up to {MaxFileBytes} bytes.");
        var buffer = new byte[file.Length];
        var count = await file.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
        if (count != buffer.Length || file.ReadByte() != -1)
            throw new IOException("File changed while reading. Retry the operation.");
        return buffer;
    }

    private static string Decode(byte[] bytes)
    {
        if (bytes.AsSpan().Contains((byte)0)) throw new DecoderFallbackException();
        var content = bytes.AsSpan();
        return Utf8.GetString(content.StartsWith(Encoding.UTF8.Preamble) ? content[Encoding.UTF8.Preamble.Length..] : content);
    }

    private static string Revision(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}

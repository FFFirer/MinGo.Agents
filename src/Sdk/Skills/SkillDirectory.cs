using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MinGo.Agents.Skills;

public sealed record SkillFile(string Name, string? Digest, SkillDocument? Document, string? ErrorCode);

/// <summary>Reads a fixed-depth directory of SKILL.md files without following symbolic links or reparse points.</summary>
public sealed class SkillDirectory(string directory)
{
    public const string FileName = "SKILL.md";
    public const int MaxCandidates = 500;
    private readonly string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    public IReadOnlyList<string> Names()
    {
        try
        {
            if (!IsPlainDirectory(root)) return [];
            var names = Directory.EnumerateDirectories(root, "*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false })
                .Select(path => Path.GetFileName(path)).Take(MaxCandidates + 1).ToArray();
            if (names.Length > MaxCandidates) throw new SkillDocumentException("skill_catalog_limit");
            Array.Sort(names, StringComparer.Ordinal);
            return names;
        }
        catch (Exception error) when (IsFileError(error)) { throw new SkillDocumentException("skill_read_failed"); }
    }

    public SkillFile Read(string name)
    {
        if (!SkillDocument.IsValidName(name)) return new(name, null, null, "skill_invalid_name");
        string? digest = null;
        try
        {
            var directory = Path.Combine(root, name);
            var path = Path.Combine(directory, FileName);
            if (!IsPlainDirectory(directory)) return new(name, null, null, "skill_file_missing");
            var file = new FileInfo(path);
            RequirePlainFile(File.GetAttributes(path));
            if (file.Length > SkillDocument.MaxBytes) return new(name, null, null, "skill_too_large");
            if (file.Length == 0) return new(name, SkillDocument.DigestOf([]), null, "skill_invalid_yaml");

            using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (!OpenedAt(stream.SafeFileHandle, path) || !IsPlainDirectory(directory))
                return new(name, null, null, "skill_unsafe_path");
            RequirePlainFile(File.GetAttributes(path));
            var buffer = ArrayPool<byte>.Shared.Rent(SkillDocument.MaxBytes + 1);
            try
            {
                var count = stream.ReadAtLeast(buffer.AsSpan(0, SkillDocument.MaxBytes + 1), SkillDocument.MaxBytes + 1, false);
                if (count > SkillDocument.MaxBytes) return new(name, null, null, "skill_too_large");
                var bytes = buffer.AsSpan(0, count);
                digest = SkillDocument.DigestOf(bytes);
                var document = SkillDocument.Parse(bytes);
                return document.Name == name ? new(name, digest, document, null)
                    : new(name, digest, null, "skill_name_mismatch");
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
        catch (SkillDocumentException error) { return new(name, digest, null, error.Code); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        { return new(name, null, null, "skill_file_missing"); }
        catch (Exception error) when (IsFileError(error)) { return new(name, null, null, "skill_read_failed"); }
    }

    /// <summary>Checks every component of an absolute path. Missing directories return false.</summary>
    public static bool IsPlainDirectory(string path)
    {
        // Start at the root so that no descendant is queried through a linked parent.
        var ancestors = new Stack<string>();
        for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
            ancestors.Push(current.FullName);
        while (ancestors.TryPop(out var directory))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(directory); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new SkillDocumentException("skill_unsafe_path");
            if ((attributes & FileAttributes.Directory) == 0) return false;
        }
        return true;
    }

    private static void RequirePlainFile(FileAttributes attributes)
    {
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
            throw new SkillDocumentException("skill_unsafe_path");
    }

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException;

    private static bool OpenedAt(SafeFileHandle handle, string path)
    {
        string? openedPath;
        if (OperatingSystem.IsLinux())
        {
            openedPath = new FileInfo($"/proc/self/fd/{handle.DangerousGetHandle()}").LinkTarget;
        }
        else if (OperatingSystem.IsWindows())
        {
            var buffer = new char[32768];
            var length = FinalWindowsPath(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0 || length >= buffer.Length) return false;
            openedPath = new string(buffer, 0, (int)length);
            if (openedPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) openedPath = @"\\" + openedPath[8..];
            else if (openedPath.StartsWith(@"\\?\", StringComparison.Ordinal)) openedPath = openedPath[4..];
        }
        else if (OperatingSystem.IsMacOS())
        {
            const int GetPath = 50;
            var buffer = new byte[1024];
            var status = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? FinalMacPathArm64(handle, GetPath, 0, 0, 0, 0, 0, 0, buffer)
                : FinalMacPath(handle, GetPath, buffer);
            var length = Array.IndexOf<byte>(buffer, 0);
            if (status != 0 || length <= 0) return false;
            openedPath = Encoding.UTF8.GetString(buffer, 0, length);
        }
        else return false;
        return string.Equals(openedPath, path,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint FinalWindowsPath(SafeFileHandle handle, [Out] char[] path, uint length, uint flags);

    [DllImport("libc", EntryPoint = "fcntl")]
    private static extern int FinalMacPath(SafeFileHandle handle, int command, [Out] byte[] buffer);

    // Darwin ARM64 passes variadic arguments on the stack. Fill the six remaining argument registers.
    [DllImport("libc", EntryPoint = "fcntl")]
    private static extern int FinalMacPathArm64(SafeFileHandle handle, int command,
        nint unused1, nint unused2, nint unused3, nint unused4, nint unused5, nint unused6, [Out] byte[] buffer);
}

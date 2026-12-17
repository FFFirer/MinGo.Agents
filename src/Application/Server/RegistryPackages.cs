using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MinGo.Agents.Skills;
using MinGo.Agents.Harness;

internal sealed record RegistryPreviewRequest(string? RegistryId, string? ItemId, string? Revision, string? SkillPath);
internal sealed record RegistryPreviewFile(string Path, long Length, string Digest);
internal sealed record RegistryPreview(string PreviewToken, DateTimeOffset ExpiresAt, string PackageId, string Version,
    string Digest, string Name, string Description, string Text, IReadOnlyList<RegistryPreviewFile> Files, string SourceUrl);
internal sealed record RegistryStaged(RegistryPreview Preview, IReadOnlyDictionary<string, byte[]> Files);
internal sealed record RegistryPackageVersion(string Version, string Digest, string Name, string Description, string Text,
    IReadOnlyList<RegistryPreviewFile> Files, string SourceUrl, IReadOnlyDictionary<string, byte[]> Content);
internal sealed record RegistryPackage(string Id, string? ActiveDigest, bool Enabled, List<RegistryPackageVersion> Versions, string Revision, string? ActiveVersion = null);
internal sealed record RegistryInstallRequest(string? PreviewToken);
internal sealed record RegistryActivateRequest(string? Digest, string? ExpectedDigest, string? ExpectedRevision, string? Version = null);

internal sealed class RegistryPackages(HttpClient http, IConfiguration configuration, IWebHostEnvironment environment, TimeProvider? clock = null) : IDisposable
{
    private const int ArchiveLimit = 10 * 1024 * 1024;
    private const int PackageLimit = 5 * 1024 * 1024;
    private readonly ConcurrentDictionary<string, RegistryStaged> stages = new();
    private readonly SemaphoreSlim downloads = new(2, 2);
    private readonly object stageGate = new();
    private Timer? stageTimer;
    public void Dispose() => stageTimer?.Dispose();
    private void PruneStages()
    {
        lock (stageGate)
            foreach (var stage in stages)
                if (stage.Value.Preview.ExpiresAt <= (clock ?? TimeProvider.System).GetUtcNow()) stages.TryRemove(stage.Key, out _);
    }

    internal static void MapRegistryPackages(WebApplication app)
    {
        app.MapPost("/api/skill-registry-previews", async (RegistryPreviewRequest request, HttpContext context, SkillSettings settings, RegistryPackages packages, CancellationToken ct) =>
        {
            if (!SettingsAccess.Allowed(context)) return Results.Json(new { code = "skill_management_forbidden" }, statusCode: 403);
            if (!settings.Enabled) return Results.Json(new { code = "skills_disabled" }, statusCode: 403);
            try { return Results.Ok(await packages.PreviewAsync(request, ct)); }
            catch (SkillManagementException e) { return Results.Json(new { code = e.Code }, statusCode: e.Status); }
            catch (SkillDocumentException e) { return Results.Json(new { code = e.Code }, statusCode: 400); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Results.Json(new { code = "registry_timeout" }, statusCode: 504); }
            catch (Exception e) when (e is HttpRequestException or InvalidDataException or IOException) { return Results.Json(new { code = "registry_unavailable" }, statusCode: 502); }
        });
        var group = app.MapGroup("/api/skill-packages");
        group.AddEndpointFilter(async (context, next) => {
            if (!SettingsAccess.Allowed(context.HttpContext)) return Results.Json(new { code = "skill_management_forbidden" }, statusCode: 403);
            if (!context.HttpContext.RequestServices.GetRequiredService<SkillSettings>().Enabled) return Results.Json(new { code = "skills_disabled" }, statusCode: 403);
            try { return await next(context); }
            catch (SkillManagementException e) { return Results.Json(new { code = e.Code }, statusCode: e.Status); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return Results.Json(new { code = "registry_storage_failed" }, statusCode: 500); }
        });
        group.MapPost("", (RegistryInstallRequest request, RegistryPackages packages) => Results.Ok(packages.Install(request.PreviewToken)));
        group.MapGet("/{id}", (string id, RegistryPackages packages) => Results.Ok(packages.Get(id)));
        group.MapPut("/{id}/active", (string id, RegistryActivateRequest request, RegistryPackages packages) => Results.Ok(packages.Activate(id, request)));
        group.MapDelete("/{id}", (string id, string? digest, string? revision, RegistryPackages packages) => { packages.Remove(id, digest, revision); return Results.NoContent(); });
    }

    private string StoreRoot => Path.Combine(environment.ContentRootPath, ServerConstants.DataDirectory, "registry-packages");
    private string PackagePath(string id)
    {
        if (id.Length != 64 || !id.All(c => char.IsAsciiHexDigit(c) && !char.IsUpper(c))) throw new SkillManagementException(404, "registry_package_not_found");
        return Path.Combine(StoreRoot, id + ".json");
    }
    private void EnsureStore()
    {
        var data = Path.GetDirectoryName(StoreRoot)!;
        Directory.CreateDirectory(data);
        if (!SkillDirectory.IsPlainDirectory(data)) throw new SkillManagementException(403, "registry_unsafe_storage");
        Directory.CreateDirectory(StoreRoot);
        if (!SkillDirectory.IsPlainDirectory(StoreRoot)) throw new SkillManagementException(403, "registry_unsafe_storage");
    }
    private IDisposable AcquireStoreLock()
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(StoreRoot).ToUpperInvariant())));
        var mutex = new Mutex(false, "MinGoRegistry-" + key);
        try { try { mutex.WaitOne(); } catch (AbandonedMutexException) { } return new StoreLock(mutex); }
        catch { mutex.Dispose(); throw; }
    }
    private sealed class StoreLock(Mutex mutex) : IDisposable
    {
        public void Dispose() { mutex.ReleaseMutex(); mutex.Dispose(); }
    }
    private RegistryPackage Read(string id)
    {
        var path = PackagePath(id);
        if (!Directory.Exists(StoreRoot) || !SkillDirectory.IsPlainDirectory(StoreRoot) || !File.Exists(path)) throw new SkillManagementException(404, "registry_package_not_found");
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new SkillManagementException(403, "registry_unsafe_storage");
        var package = JsonSerializer.Deserialize<RegistryPackage>(File.ReadAllBytes(path));
        if (package is null || package.Id != id || package.Versions is null || package.Versions.Count > 20 ||
            package.Versions.Any(v => v is null || v.Content is null || v.Files is null || v.Content.Count > 500 || v.Files.Count > 500 ||
                v.Content.Any(f => f.Key is null || f.Value is null) || v.Files.Any(f => f is null || f.Path is null || f.Digest is null)))
            throw new SkillManagementException(500, "registry_storage_failed");
        return package;
    }
    private void Save(RegistryPackage package)
    {
        EnsureStore();
        var path = PackagePath(package.Id);
        var entries = Directory.EnumerateFiles(StoreRoot, "*.json").ToArray();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(package);
        var oldLength = File.Exists(path) ? new FileInfo(path).Length : 0;
        if ((!File.Exists(path) && entries.Length >= 500) || entries.Sum(p => new FileInfo(p).Length) - oldLength + bytes.LongLength > 64L * 1024 * 1024)
            throw new SkillManagementException(409, "registry_storage_limit");
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new SkillManagementException(403, "registry_unsafe_storage");
        var temporary = Path.Combine(StoreRoot, Guid.NewGuid().ToString("N") + ".tmp");
        try {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }
    private static object Public(RegistryPackage package) => new { id = package.Id, activeDigest = package.ActiveDigest, activeVersion = package.ActiveVersion, enabled = package.Enabled, revision = package.Revision,
        versions = package.Versions.Select(v => new { version = v.Version, digest = v.Digest, name = v.Name, description = v.Description, files = v.Files, sourceUrl = v.SourceUrl }).ToArray() };
    internal object Get(string id) { lock (stageGate) return Public(Read(id)); }
    internal IReadOnlyList<RegistryPackage> ListPackages()
    {
        lock (stageGate)
        {
            if (!Directory.Exists(StoreRoot)) return [];
            if (!SkillDirectory.IsPlainDirectory(StoreRoot)) throw new SkillManagementException(403, "registry_unsafe_storage");
            var results = new List<RegistryPackage>();
            foreach (var path in Directory.EnumerateFiles(StoreRoot, "*.json"))
            {
                var id = Path.GetFileNameWithoutExtension(path);
                if (id.Length != 64 || !id.All(c => char.IsAsciiHexDigit(c) && !char.IsUpper(c))) continue;
                try { results.Add(Read(id)); }
                catch (Exception e) when (e is SkillManagementException or IOException or UnauthorizedAccessException or JsonException) { }
            }
            return results;
        }
    }
    internal RegistryPackage SetEnabled(string id, string digest, bool enabled, string? revision)
    {
        lock (stageGate)
        {
            using var storeLock = AcquireStoreLock();
            var package = Read(id);
            if (package.ActiveDigest != digest || package.Revision != revision) throw new SkillManagementException(409, "skill_version_changed");
            if (enabled && Snapshot(package) is null) throw new SkillManagementException(409, "registry_package_changed");
            package = package with { Enabled = enabled, Revision = Guid.NewGuid().ToString("N") };
            Save(package);
            return package;
        }
    }
    internal SkillSnapshot? Resolve(string id, string digest)
    {
        lock (stageGate)
        {
            RegistryPackage package;
            try { package = Read(id); }
            catch (SkillManagementException e) when (e.Status == 404) { return null; }
            return package.Enabled && package.ActiveDigest == digest ? Snapshot(package) : null;
        }
    }
    internal static SkillSnapshot? Snapshot(RegistryPackage package)
    {
        var version = package.Versions.FirstOrDefault(v => v.Digest == package.ActiveDigest && (package.ActiveVersion is null || v.Version == package.ActiveVersion));
        if (version is null || version.Content.Count != version.Files.Count ||
            version.Files.Select(f => f.Path).Distinct(StringComparer.Ordinal).Count() != version.Files.Count ||
            version.Files.Any(f => f.Length < 0 || f.Digest.Length != 64 || !f.Digest.All(char.IsAsciiHexDigit))) return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in version.Files.OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            if (!version.Content.TryGetValue(file.Path, out var bytes) || bytes.LongLength != file.Length || Convert.ToHexString(SHA256.HashData(bytes)) != file.Digest) return null;
            var name = Encoding.UTF8.GetBytes(file.Path);
            hash.AppendData(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(name.Length)));
            hash.AppendData(name);
            hash.AppendData(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(file.Length)));
            hash.AppendData(Convert.FromHexString(file.Digest));
        }
        if (Convert.ToHexString(hash.GetHashAndReset()) != version.Digest || !version.Content.TryGetValue("SKILL.md", out var skill)) return null;
        try
        {
            var document = SkillDocument.Parse(skill);
            var descriptor = new SkillDescriptor("registry:" + package.Id, document.Name, "registry", document.Description, version.Digest)
            { RequiresWorkspace = document.RequiresWorkspace, RequiredTools = document.RequiredTools };
            var resources = new List<SkillResource>();
            var total = 0;
            var utf8 = new UTF8Encoding(false, true);
            foreach (var file in version.Files.OrderBy(f => f.Path, StringComparer.Ordinal))
            {
                if (file.Path.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase) ||
                    file.Path.Split('/').Any(p => p.Equals("scripts", StringComparison.OrdinalIgnoreCase)) ||
                    !new[] { ".md", ".txt", ".json", ".yaml", ".yml", ".csv" }.Contains(Path.GetExtension(file.Path), StringComparer.OrdinalIgnoreCase)) continue;
                if (file.Length > 128 * 1024 || total + file.Length > 512 * 1024) continue;
                try {
                    var text = utf8.GetString(version.Content[file.Path]);
                    resources.Add(new(file.Path, text, file.Digest));
                    total += (int)file.Length;
                }
                catch (DecoderFallbackException) { }
            }
            return new(descriptor, document.Text) { Resources = resources };
        }
        catch (SkillDocumentException) { return null; }
    }
    internal object Install(string? token)
    {
        lock (stageGate)
        {
            using var storeLock = AcquireStoreLock();
            PruneStages();
            if (token is null || !stages.TryGetValue(token, out var stage))
                throw new SkillManagementException(409, "registry_preview_expired");
            var preview = stage.Preview;
            foreach (var file in preview.Files)
                if (!stage.Files.TryGetValue(file.Path, out var bytes) || bytes.Length != file.Length || Convert.ToHexString(SHA256.HashData(bytes)) != file.Digest)
                    throw new SkillManagementException(409, "registry_preview_changed");
            var path = PackagePath(preview.PackageId);
            var package = File.Exists(path) ? Read(preview.PackageId) : new RegistryPackage(preview.PackageId, preview.Digest, false, [], Guid.NewGuid().ToString("N"), preview.Version);
            if (!package.Versions.Any(v => v.Version == preview.Version && v.Digest == preview.Digest))
            {
                if (package.Versions.Count >= 20) throw new SkillManagementException(409, "registry_version_limit");
                package.Versions.Add(new(preview.Version, preview.Digest, preview.Name, preview.Description, preview.Text, preview.Files, preview.SourceUrl, stage.Files));
            }
            package = package with { Revision = Guid.NewGuid().ToString("N") };
            Save(package);
            stages.TryRemove(token, out _);
            return Public(package);
        }
    }
    internal object Activate(string id, RegistryActivateRequest request)
    {
        lock (stageGate)
        {
            using var storeLock = AcquireStoreLock();
            var package = Read(id);
            if (package.ActiveDigest != request.ExpectedDigest || package.Revision != request.ExpectedRevision) throw new SkillManagementException(409, "registry_version_changed");
            var matches = package.Versions.Where(v => v.Digest == request.Digest && (request.Version is null || v.Version == request.Version)).ToArray();
            if (matches.Length != 1) throw new SkillManagementException(matches.Length == 0 ? 404 : 400, "registry_version_not_found");
            package = package with { ActiveDigest = request.Digest, ActiveVersion = matches[0].Version, Enabled = false, Revision = Guid.NewGuid().ToString("N") };
            Save(package);
            return Public(package);
        }
    }
    internal void Remove(string id, string? digest, string? revision)
    {
        lock (stageGate)
        {
            using var storeLock = AcquireStoreLock();
            var package = Read(id);
            if (package.ActiveDigest != digest || package.Revision != revision) throw new SkillManagementException(409, "registry_version_changed");
            File.Delete(PackagePath(id));
        }
    }

    internal async Task<RegistryPreview> PreviewAsync(RegistryPreviewRequest request, CancellationToken ct)
    {
        lock (stageGate)
        {
            foreach (var stage in stages) if (stage.Value.Preview.ExpiresAt <= (clock ?? TimeProvider.System).GetUtcNow()) stages.TryRemove(stage.Key, out _);
            if (stages.Count >= 20) throw new SkillManagementException(429, "registry_preview_limit");
        }
        if (!await downloads.WaitAsync(0, ct)) throw new SkillManagementException(429, "registry_preview_limit");
        try { return await PreviewCoreAsync(request, ct); }
        finally { downloads.Release(); }
    }

    private async Task<RegistryPreview> PreviewCoreAsync(RegistryPreviewRequest request, CancellationToken ct)
    {
        if (request.RegistryId != "github" || request.ItemId is not { } repo || request.Revision is not { } sha ||
            request.SkillPath is not { } path || !ValidRepository(repo) || sha.Length != 40 || !sha.All(char.IsAsciiHexDigit) || !ValidPath(path, true))
            throw new SkillManagementException(400, "registry_invalid_reference");
        var allowed = configuration.GetSection("SkillRegistry:GitHub:Repositories").Get<string[]>() ?? [];
        if (!allowed.Contains(repo, StringComparer.OrdinalIgnoreCase)) throw new SkillManagementException(403, "registry_repository_forbidden");
        sha = sha.ToLowerInvariant();
        var pinned = configuration.GetSection("SkillRegistry:GitHub:Commits").Get<string[]>() ?? [];
        if (!pinned.Contains(repo + "@" + sha, StringComparer.OrdinalIgnoreCase)) throw new SkillManagementException(403, "registry_commit_forbidden");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var message = new HttpRequestMessage(HttpMethod.Get, $"https://codeload.github.com/{repo}/zip/{sha}");
        message.Headers.UserAgent.ParseAdd("MinGo-Agents/1.0");
        using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode) throw new SkillManagementException(502, "registry_unavailable");
        if (response.Content.Headers.ContentLength > ArchiveLimit) throw new SkillManagementException(413, "registry_archive_too_large");
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int count;
        while ((count = await input.ReadAsync(chunk, timeout.Token)) > 0)
        {
            if (buffer.Length + count > ArchiveLimit) throw new SkillManagementException(413, "registry_archive_too_large");
            buffer.Write(chunk, 0, count);
        }
        buffer.Position = 0;
        using var zip = new ZipArchive(buffer, ZipArchiveMode.Read);
        if (zip.Entries.Count > 5000) throw new SkillManagementException(413, "registry_archive_too_large");
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tree = new Dictionary<string, (string Path, bool Directory)>(StringComparer.OrdinalIgnoreCase);
        string? root = null;
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            timeout.Token.ThrowIfCancellationRequested();
            var full = entry.FullName;
            if (full.Contains('\\') || full.StartsWith('/') || full.Split('/').Any(p => p is "." or "..")) throw new SkillManagementException(400, "registry_unsafe_archive");
            var slash = full.IndexOf('/');
            if (slash < 1) throw new SkillManagementException(400, "registry_unsafe_archive");
            root ??= full[..slash];
            if (!full.StartsWith(root + "/", StringComparison.Ordinal)) throw new SkillManagementException(400, "registry_unsafe_archive");
            var relative = full[(slash + 1)..];
            var mode = (entry.ExternalAttributes >> 16) & 0xF000;
            if ((entry.ExternalAttributes & 0x400) != 0 || mode != 0 && mode != 0x8000 && mode != 0x4000) throw new SkillManagementException(400, "registry_unsafe_archive");
            if (relative.Length == 0)
            {
                if (mode == 0x8000) throw new SkillManagementException(400, "registry_unsafe_archive");
                continue;
            }
            var isDirectory = relative.EndsWith('/');
            var canonical = isDirectory ? relative[..^1] : relative;
            if (!ValidPath(canonical, false) || !seen.Add(canonical) || (isDirectory && mode == 0x8000) || (!isDirectory && mode == 0x4000))
                throw new SkillManagementException(400, "registry_unsafe_archive");
            var segments = canonical.Split('/');
            for (var i = 1; i <= segments.Length; i++)
            {
                var node = string.Join('/', segments.Take(i));
                var directory = i < segments.Length || isDirectory;
                if (tree.TryGetValue(node, out var existing) && (existing.Path != node || existing.Directory != directory))
                    throw new SkillManagementException(400, "registry_unsafe_archive");
                tree[node] = (node, directory);
            }
            if (isDirectory) continue;
            var prefix = path.Length == 0 ? "" : path + "/";
            if (!relative.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var name = relative[prefix.Length..];
            if (name == "SKILL.md" && entry.Length > SkillDocument.MaxBytes) throw new SkillManagementException(413, "skill_too_large");
            if (name.Length == 0 || files.Count >= 500 || entry.Length > PackageLimit || (total += entry.Length) > PackageLimit)
                throw new SkillManagementException(413, "registry_package_too_large");
            using var content = entry.Open();
            using var output = new MemoryStream();
            while ((count = content.Read(chunk, 0, chunk.Length)) > 0)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (output.Length + count > entry.Length || output.Length + count > PackageLimit) throw new SkillManagementException(413, "registry_package_too_large");
                output.Write(chunk, 0, count);
            }
            if (output.Length != entry.Length) throw new SkillManagementException(400, "registry_unsafe_archive");
            files.Add(name, output.ToArray());
        }
        if (!files.TryGetValue("SKILL.md", out var skill)) throw new SkillManagementException(400, "skill_file_missing");
        var document = SkillDocument.Parse(skill);
        if (path.Length > 0 && !string.Equals(document.Name, path.Split('/')[^1], StringComparison.Ordinal))
            throw new SkillManagementException(400, "skill_name_mismatch");
        var manifest = files.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => new RegistryPreviewFile(f.Key, f.Value.Length, Convert.ToHexString(SHA256.HashData(f.Value)))).ToArray();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in manifest)
        {
            var name = Encoding.UTF8.GetBytes(file.Path);
            hash.AppendData(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(name.Length)));
            hash.AppendData(name);
            hash.AppendData(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(file.Length)));
            hash.AppendData(Convert.FromHexString(file.Digest));
        }
        var digest = Convert.ToHexString(hash.GetHashAndReset());
        var packageId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("github\n" + repo.ToLowerInvariant() + "\n" + path))).ToLowerInvariant();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var preview = new RegistryPreview(token, (clock ?? TimeProvider.System).GetUtcNow().AddMinutes(10), packageId, sha, digest, document.Name, document.Description, document.Text, manifest, $"https://github.com/{repo}/tree/{sha}/" + string.Join('/', path.Split('/').Select(Uri.EscapeDataString)));
        lock (stageGate)
        {
            foreach (var stage in stages) if (stage.Value.Preview.ExpiresAt <= (clock ?? TimeProvider.System).GetUtcNow()) stages.TryRemove(stage.Key, out _);
            if (stages.Count >= 20) throw new SkillManagementException(429, "registry_preview_limit");
            stages[token] = new(preview, files);
            stageTimer ??= new Timer(_ => PruneStages(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        }
        return preview;
    }

    private static bool ValidRepository(string repo) => repo.Split('/') is [var owner, var name] &&
        owner.Length is > 0 and <= 100 && name.Length is > 0 and <= 100 && owner != "." && owner != ".." && name != "." && name != ".." &&
        (owner + name).All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    private static bool ValidPath(string path, bool allowEmpty) => (allowEmpty && path.Length == 0) ||
        path.Length is > 0 and <= 512 && path.Split('/').All(p => p.Length is > 0 and <= 100 && p is not "." and not ".." &&
            p.All(c => !char.IsControl(c) && c is not '\\' and not ':' and not '<' and not '>' and not '"' and not '|' and not '?' and not '*') && !p.EndsWith('.') && !p.EndsWith(' ') && !IsDevice(p));
    private static bool IsDevice(string segment)
    {
        var name = segment.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) && "123456789¹²³".Contains(name[3]);
    }
}

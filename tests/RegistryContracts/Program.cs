using System.IO.Compression;
using System.Diagnostics;
using System.Text.Json;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

if (args.Length == 4 && args[0] == "race")
{
    var child = new RegistryPackages(new HttpClient(), new ConfigurationBuilder().Build(), new TestEnvironment(args[1]));
    try { child.SetEnabled(args[2], args[3].Split(':')[0], true, args[3].Split(':')[1]); Console.WriteLine("won"); }
    catch (SkillManagementException e) when (e.Status == 409) { Console.WriteLine("lost"); }
    return;
}

var root = Path.Combine(Path.GetTempPath(), "mingo-registry-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
        ["SkillRegistry:SkillsSh:Enabled"] = "true",
        ["SkillRegistry:GitHub:Repositories:0"] = "owner/repo",
        ["SkillRegistry:GitHub:Commits:0"] = "owner/repo@" + new string('a', 40)
    }).Build();
    var zip = Archive(new Dictionary<string, string> {
        ["repo/skill/SKILL.md"] = "---\nname: skill\ndescription: Test skill.\n---\nBody.\n",
        ["repo/skill/references/readme.md"] = "reference",
        ["repo/skill/scripts/run.sh"] = "echo danger"
    });
    var handler = new FakeHandler(zip);
    var searchHandler = new FakeHandler(Encoding.UTF8.GetBytes("{\"data\":[{\"id\":\"owner/repo/skill\",\"name\":\"skill\",\"source\":\"owner/repo\",\"installs\":4}]}"));
    ISkillRegistryAdapter registry = new SkillsShRegistry(config, new HttpClient(searchHandler));
    var search = await registry.SearchAsync("skill", null, CancellationToken.None);
    Check(((IStatusCodeHttpResult)search).StatusCode == 200, "search success");
    var cursor = await registry.SearchAsync("skill", "next", CancellationToken.None);
    Check(((IStatusCodeHttpResult)cursor).StatusCode == 400, "unsupported cursor");
    searchHandler.Status = HttpStatusCode.Unauthorized;
    var auth = await registry.SearchAsync("skill", null, CancellationToken.None);
    Check(((IStatusCodeHttpResult)auth).StatusCode == 502, "auth failure");
    searchHandler.Status = HttpStatusCode.TooManyRequests;
    var rate = await registry.SearchAsync("skill", null, CancellationToken.None);
    Check(((IStatusCodeHttpResult)rate).StatusCode == 429, "rate limit");
    searchHandler.RetryDate = DateTimeOffset.UtcNow.AddMinutes(2);
    var datedRate = await registry.SearchAsync("skill", null, CancellationToken.None);
    var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider() };
    context.Response.Body = new MemoryStream();
    await datedRate.ExecuteAsync(context);
    Check(int.TryParse(context.Response.Headers.RetryAfter, out var retrySeconds) && retrySeconds is > 0 and <= 120, "date Retry-After");
    searchHandler.RetryDate = null;
    searchHandler.Status = HttpStatusCode.OK;
    searchHandler.Payload = Encoding.UTF8.GetBytes("{\"id\":\"owner/repo/skill\",\"source\":\"owner/repo\",\"slug\":\"skill\",\"installs\":4}");
    Check(((IStatusCodeHttpResult)await registry.GetAsync("owner/repo/skill", CancellationToken.None)).StatusCode == 200, "detail");
    Check(((IStatusCodeHttpResult)await registry.GetAsync("../secret", CancellationToken.None)).StatusCode == 400, "detail traversal");
    var packages = new RegistryPackages(new HttpClient(handler), config, new TestEnvironment(root));
    var request = new RegistryPreviewRequest("github", "owner/repo", new string('a', 40), "skill");
    handler.Status = HttpStatusCode.Redirect;
    try { await packages.PreviewAsync(request, CancellationToken.None); throw new Exception("redirect accepted"); }
    catch (SkillManagementException e) when (e.Code == "registry_unavailable") { }
    handler.Status = HttpStatusCode.OK;
    var preview = await packages.PreviewAsync(request, CancellationToken.None);
    Check(preview.Files.Count == 3, "preview files");
    handler.Payload = Array.Empty<byte>(); // Installation consumes the staged bytes, not the changed upstream.
    packages.Install(preview.PreviewToken);
    try { packages.Install(preview.PreviewToken); throw new Exception("token reused"); }
    catch (SkillManagementException e) when (e.Code == "registry_preview_expired") { }
    packages = new RegistryPackages(new HttpClient(handler), config, new TestEnvironment(root));
    var package = packages.ListPackages().Single();
    Check(!package.Enabled && package.ActiveDigest == preview.Digest, "initially disabled");
    Check(packages.Resolve(package.Id, preview.Digest) is null, "disabled resolve");
    try { packages.SetEnabled(package.Id, preview.Digest, true, "stale"); throw new Exception("stale enable accepted"); }
    catch (SkillManagementException e) when (e.Status == 409) { }
    package = packages.SetEnabled(package.Id, preview.Digest, true, package.Revision);
    var exe = Environment.ProcessPath!;
    Process StartRacer()
    {
        var info = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) info.ArgumentList.Add(typeof(TestEnvironment).Assembly.Location);
        foreach (var arg in new[] { "race", root, package.Id, preview.Digest + ":" + package.Revision }) info.ArgumentList.Add(arg);
        return Process.Start(info)!;
    }
    using (var a = StartRacer())
    using (var b = StartRacer())
    {
        var outputA = await a.StandardOutput.ReadToEndAsync();
        var outputB = await b.StandardOutput.ReadToEndAsync();
        await a.WaitForExitAsync(); await b.WaitForExitAsync();
        Check(a.ExitCode == 0 && b.ExitCode == 0 && new[] { outputA.Trim(), outputB.Trim() }.Order().SequenceEqual(new[] { "lost", "won" }), "cross-process revision race");
    }
    package = packages.ListPackages().Single();
    var storedPath = Path.Combine(root, "data", "registry-packages", package.Id + ".json");
    var original = File.ReadAllBytes(storedPath);
    if (OperatingSystem.IsWindows())
    {
        using (var blocked = new FileStream(storedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try { packages.SetEnabled(package.Id, preview.Digest, false, package.Revision); throw new Exception("blocked replacement succeeded"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        Check(File.ReadAllBytes(storedPath).SequenceEqual(original), "failed replacement preserves package");
        Check(!Directory.EnumerateFiles(Path.GetDirectoryName(storedPath)!, "*.tmp").Any(), "failed replacement removes temporary file");
    }
    File.WriteAllText(storedPath, "{broken");
    Check(packages.ListPackages().Count == 0, "corrupt package skipped");
    File.WriteAllBytes(storedPath, original);
    var snapshot = packages.Resolve(package.Id, preview.Digest)!;
    Check(snapshot.Resources is [{ Path: "references/readme.md", Text: "reference" }], "resource projection");
    handler.Payload = Archive(new Dictionary<string, string> {
        ["repo/skill/SKILL.md"] = "---\nname: skill\ndescription: Test skill.\n---\nBody.\n",
        ["repo/skill/references/readme.md"] = "changed reference",
        ["repo/skill/scripts/run.sh"] = "echo danger"
    });
    var updated = await packages.PreviewAsync(request, CancellationToken.None);
    Check(updated.Digest != preview.Digest && updated.PackageId == preview.PackageId, "resource changes package digest");
    packages.Install(updated.PreviewToken);
    package = packages.ListPackages().Single();
    Check(package.ActiveDigest == preview.Digest && package.Enabled, "candidate does not replace active");
    packages.Activate(package.Id, new(updated.Digest, preview.Digest, package.Revision, updated.Version));
    package = packages.ListPackages().Single();
    Check(!package.Enabled && packages.Resolve(package.Id, updated.Digest) is null, "update requires reapproval");
    packages.Activate(package.Id, new(preview.Digest, updated.Digest, package.Revision, preview.Version));
    package = packages.ListPackages().Single();
    packages.Activate(package.Id, new(preview.Digest, preview.Digest, package.Revision));
    package = packages.ListPackages().Single();
    Check(!package.Enabled, "activation requires approval");
    try { packages.Activate(package.Id, new(preview.Digest, preview.Digest, "stale")); throw new Exception("stale revision accepted"); }
    catch (SkillManagementException e) when (e.Status == 409) { }
    packages.Remove(package.Id, preview.Digest, package.Revision);
    Check(packages.ListPackages().Count == 0, "removed");
    handler.Payload = zip;
    var limited = await packages.PreviewAsync(request, CancellationToken.None);
    var filler = Path.Combine(root, "data", "registry-packages", "filler.json");
    using (var stream = File.Create(filler)) stream.SetLength(64L * 1024 * 1024);
    try { packages.Install(limited.PreviewToken); throw new Exception("storage limit ignored"); }
    catch (SkillManagementException e) when (e.Code == "registry_storage_limit") { }
    File.Delete(filler);
    packages.Install(limited.PreviewToken);
    Check(packages.ListPackages().Count == 1, "retry after quota failure");
    handler.Payload = Archive(new Dictionary<string, string> { ["repo/skill/SKILL.md"] = "---\nname: skill\ndescription: Test.\n---\nBody", ["repo/Tools/a"] = "a", ["repo/tools/b"] = "b" });
    try { await packages.PreviewAsync(request, CancellationToken.None); throw new Exception("case collision accepted"); }
    catch (SkillManagementException e) when (e.Code == "registry_unsafe_archive") { }
    handler.Payload = zip;
    var clock = new TestClock();
    using var timedPackages = new RegistryPackages(new HttpClient(handler), config, new TestEnvironment(root), clock);
    var expiring = await timedPackages.PreviewAsync(request, CancellationToken.None);
    clock.Now = clock.Now.AddMinutes(11);
    try { timedPackages.Install(expiring.PreviewToken); throw new Exception("expired stage installed"); }
    catch (SkillManagementException e) when (e.Code == "registry_preview_expired") { }
    using (var badZip = new MemoryStream())
    {
        using (var archive = new ZipArchive(badZip, ZipArchiveMode.Create, true))
        {
            var link = archive.CreateEntry("repo/skill/link");
            link.ExternalAttributes = unchecked((int)0xA0000000);
        }
        handler.Payload = badZip.ToArray();
        try { await packages.PreviewAsync(request, CancellationToken.None); throw new Exception("link accepted"); }
        catch (SkillManagementException e) when (e.Code == "registry_unsafe_archive") { }
    }
    using (var largeZip = new MemoryStream())
    {
        using (var archive = new ZipArchive(largeZip, ZipArchiveMode.Create, true))
            for (var i = 0; i < 5001; i++) archive.CreateEntry($"repo/{i}");
        handler.Payload = largeZip.ToArray();
        try { await packages.PreviewAsync(request, CancellationToken.None); throw new Exception("entry limit ignored"); }
        catch (SkillManagementException e) when (e.Code == "registry_archive_too_large") { }
    }
    Console.WriteLine("Registry contracts passed.");
}
finally { Directory.Delete(root, true); }

static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
static byte[] Archive(Dictionary<string, string> files)
{
    using var output = new MemoryStream();
    using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
        foreach (var file in files) { using var writer = new StreamWriter(zip.CreateEntry(file.Key).Open(), new UTF8Encoding(false)); writer.Write(file.Value); }
    return output.ToArray();
}
sealed class FakeHandler(byte[] payload) : HttpMessageHandler
{
    public byte[] Payload { get; set; } = payload;
    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
    public DateTimeOffset? RetryDate { get; set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(CreateResponse());
    private HttpResponseMessage CreateResponse()
    {
        var response = new HttpResponseMessage(Status) { Content = new ByteArrayContent(Payload) };
        if (RetryDate is { } date) response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(date);
        return response;
    }
}
sealed class TestEnvironment(string root) : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "RegistryContracts";
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    public string WebRootPath { get; set; } = root;
    public string EnvironmentName { get; set; } = "Testing";
    public string ContentRootPath { get; set; } = root;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}


sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
}

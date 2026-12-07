
using MinGo.Agents.Harness;
using Microsoft.Extensions.FileProviders;
using Microsoft.AspNetCore.DataProtection;
using MinGo.Agents.Core;
using MinGo.Agents.Providers;
using MinGo.Agents.Tools;

var builder = WebApplication.CreateBuilder(args);
if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
    builder.WebHost.UseUrls("http://127.0.0.1:5080");

builder.Services.AddProblemDetails();
builder.Services.AddSingleton(_ => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }));
builder.Services.AddSingleton<ISessionStore>(_ => new FileSessionStore(Path.GetFullPath(
    builder.Configuration["Agent:SessionDirectory"] ?? "data/harness-sessions", builder.Environment.ContentRootPath)));
var dataProtection = builder.Services.AddDataProtection().SetApplicationName("MinGo.Agents");
if (OperatingSystem.IsWindows())
{
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(
        Path.Combine(builder.Environment.ContentRootPath, "data", "credential-keyring")));
    dataProtection.ProtectKeysWithDpapi();
}
builder.Services.AddSingleton<ProviderCredentials>();
builder.Services.AddSingleton<TurnExecutions>();
builder.Services.AddSingleton(ProviderDirectory.Suppliers);
builder.Services.AddSingleton(ProtocolModelProvider.DefaultProtocols);
builder.Services.AddSingleton<ProviderSettings>();
builder.Services.AddSingleton<ToolSettings>();
builder.Services.AddSingleton<McpSettings>();
using var mcpHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
var mcp = builder.Configuration.GetSection("Agent:Tools:Mcp");
var mcpEndpoint = mcp["Endpoint"];
if (!string.IsNullOrWhiteSpace(mcpEndpoint))
{
    if (!Uri.TryCreate(mcpEndpoint, UriKind.Absolute, out var endpoint) ||
        !(endpoint.Scheme == "https" || endpoint.Scheme == "http" && endpoint.IsLoopback) ||
        endpoint.UserInfo.Length > 0 || endpoint.Fragment.Length > 0)
        throw new InvalidOperationException("MCP requires HTTPS or loopback HTTP.");
    var toolName = mcp["ToolName"];
    var timeoutSeconds = mcp.GetValue("TimeoutSeconds", 15);
    if (string.IsNullOrWhiteSpace(toolName) || timeoutSeconds is < 1 or > 90)
        throw new InvalidOperationException("Configure MCP ToolName and a timeout between 1 and 90 seconds.");
    builder.Services.AddSingleton(await McpReadOnlyTool.DiscoverAsync(mcpHttp, endpoint, toolName,
        TimeSpan.FromSeconds(timeoutSeconds), CancellationToken.None));
}
builder.Services.AddSingleton(sp =>
{
    var settings = sp.GetRequiredService<ProviderSettings>();
    var (providers, models) = settings.Build(settings.Current);
    var limits = builder.Configuration.GetSection("Agent:Concurrency");
    var admission = new TurnAdmission(limits.GetValue("MaxActiveTurns", 8),
        limits.GetValue("DefaultMaxActiveTurnsPerProvider", 4),
        limits.GetSection("Providers").GetChildren().ToDictionary(
            section => section.Key, section => section.GetValue<int>("MaxActiveTurns")));
    var rates = builder.Configuration.GetSection("Agent:UsageRates").Get<UsageRate[]>() ?? [];
    if (rates.Any(rate => rate.Input < 0 || rate.Output < 0 || rate.CacheRead < 0 || rate.CacheWrite < 0 ||
        string.IsNullOrWhiteSpace(rate.Currency) || string.IsNullOrWhiteSpace(rate.Version)) ||
        rates.GroupBy(rate => (rate.Provider, rate.Model, rate.EffectiveFrom)).Any(group => group.Count() > 1))
        throw new InvalidOperationException("Invalid or conflicting Agent:UsageRates.");
    return new AgentRuntime(sp.GetRequiredService<ISessionStore>(), providers, models, admission,
        sp.GetRequiredService<ToolSettings>().Build(), harnesses: ApplicationHarnesses.Build(!string.IsNullOrWhiteSpace(mcpEndpoint)),
        workspaceTools: sp.GetRequiredService<ToolSettings>().ResolveWorkspace,
        workspaceRules: sp.GetRequiredService<ToolSettings>().ResolveWorkspaceRules,
        price: call => UsageRate.Estimate(rates, call),
        generalTools: sp.GetRequiredService<McpSettings>().Tools,
        requiresApproval: call => McpConnection.IsManagedTool(call.Name) || call.Name == "workspace_command" || call.Name == "workspace_edit" &&
            builder.Configuration.GetValue("Agent:Approval:RequireWorkspaceEdit", true));
});

var app = builder.Build();
_ = app.Services.GetRequiredService<AgentRuntime>();
app.UseExceptionHandler();
var frontendDist = Path.GetFullPath("../Web/dist", app.Environment.ContentRootPath);
if (!app.Environment.WebRootFileProvider.GetFileInfo("index.html").Exists && Directory.Exists(frontendDist))
{
    app.Environment.WebRootPath = frontendDist;
    app.Environment.WebRootFileProvider = new PhysicalFileProvider(frontendDist);
}
app.UseStaticFiles();
await app.Services.GetRequiredService<McpSettings>().LoadAsync(app.Lifetime.ApplicationStopping);
McpSettings.Map(app);
app.MapAgentApi();
app.MapUsageApi();
app.MapGet("/settings", () => Results.Redirect("/settings/providers"));
app.MapGet("/settings.html", () => Results.Redirect("/settings/providers"));
app.MapFallbackToFile("/usage", "index.html");
app.MapFallbackToFile("/settings/usage", "index.html");
app.MapFallbackToFile("/settings/usage/sessions/{session:guid}/runs/{run:guid}", "index.html");
app.MapFallbackToFile("/", "index.html");
app.MapFallbackToFile("/sessions/{id:guid}", "index.html");
app.MapFallbackToFile("/h/{harnessId}", "index.html");
app.MapFallbackToFile("/h/{harnessId}/sessions/{id:guid}", "index.html");
app.MapFallbackToFile("/settings/providers", "index.html");
app.MapFallbackToFile("/settings/tools", "index.html");
app.MapFallbackToFile("/settings/workspaces", "index.html");
app.MapFallbackToFile("/settings/harnesses", "index.html");
app.MapFallbackToFile("/settings/providers/new", "index.html");
app.MapFallbackToFile("/settings/providers/{id}/edit", "index.html");
app.Run();

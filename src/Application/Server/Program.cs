
using MinGo.Agents.Harness;
using Microsoft.Extensions.FileProviders;
using Microsoft.AspNetCore.DataProtection;
using MinGo.Agents.Core;
using MinGo.Agents.Providers;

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
        sp.GetRequiredService<ToolSettings>().Build(), harnesses: ApplicationHarnesses.BuiltIn,
        workspaceTools: sp.GetRequiredService<ToolSettings>().ResolveWorkspace,
        workspaceRules: sp.GetRequiredService<ToolSettings>().ResolveWorkspaceRules,
        price: call => UsageRate.Estimate(rates, call),
        requiresApproval: call => call.Name == "workspace_edit" &&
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

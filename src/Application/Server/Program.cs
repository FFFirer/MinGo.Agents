using MinGo.Agents.Hosting;
using MinGo.Agents.Harness;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.FileProviders;
using Microsoft.AspNetCore.DataProtection;
using MinGo.Agents.Core;
using MinGo.Agents.Providers;
using MinGo.Agents.Tools;

const string DefaultUrl = "http://127.0.0.1:5080";
const string IndexFile = "index.html";
const string ProvidersSettingsRoute = "/settings/providers";

if (args is ["migrate-json", var source, var destination])
{
    if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);
    var imported = await new SqliteSessionStore(destination).ImportJsonAsync(source);
    Console.WriteLine($"Imported {imported} session(s).");
    return;
}
if (args.FirstOrDefault() == "migrate-json")
    throw new ArgumentException("Usage: migrate-json <source-directory> <database-file>");

var builder = WebApplication.CreateBuilder(args);
using var telemetry = ServerTelemetry.Start(builder.Configuration);
if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
    builder.WebHost.UseUrls(DefaultUrl);

builder.Services.AddProblemDetails();
builder.AddWorkflows();
builder.Services.AddOptions<AgentOptions>().BindConfiguration(AgentOptions.SectionName);
builder.Services.AddSingleton(_ => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }));
builder.Services.AddSingleton<ISessionStore>(sp =>
{
    var options = sp.GetRequiredService<IOptions<AgentOptions>>().Value;
    var root = builder.Environment.ContentRootPath;
    return string.IsNullOrWhiteSpace(options.SessionDatabase)
        ? new FileSessionStore(Path.GetFullPath(options.SessionDirectory, root))
        : new SqliteSessionStore(Path.GetFullPath(options.SessionDatabase, root));
});
builder.Services.AddSingleton<SessionQueries>();
builder.Services.AddSingleton<RemoteAgents>();
builder.Services.AddSingleton<IModelCallStore>(sp =>
{
    var options = sp.GetRequiredService<IOptions<AgentOptions>>().Value;
    var root = builder.Environment.ContentRootPath;
    return string.IsNullOrWhiteSpace(options.SessionDatabase)
        ? new FileModelCallStore(Path.GetFullPath(options.SessionDirectory, root) + "-model-calls")
        : new SqliteModelCallStore(Path.GetFullPath(options.SessionDatabase, root));
});
builder.Services.AddSingleton<UsageQueries>();
var dataProtection = builder.Services.AddDataProtection().SetApplicationName(ServerConstants.ApplicationName);
if (OperatingSystem.IsWindows())
{
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(
        Path.Combine(builder.Environment.ContentRootPath, ServerConstants.DataDirectory, "credential-keyring")));
    dataProtection.ProtectKeysWithDpapi();
}
builder.Services.AddSingleton<ProviderCredentials>();
builder.Services.AddSingleton(sp => new RunHost(sp.GetRequiredService<AgentRuntime>(),
    sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping,
    reportError: (sessionId, errorType) => sp.GetRequiredService<ILogger<RunHost>>()
        .LogDebug("Execution ended for session {SessionId} ({ErrorType})", sessionId, errorType)));
foreach (var supplier in ProviderDirectory.Suppliers.Adapters)
    builder.Services.AddSingleton(supplier);
foreach (var protocol in ProtocolModelProvider.DefaultProtocols.Values)
    builder.Services.AddSingleton(protocol);
builder.Services.AddSingleton(sp => new SupplierRegistry(sp.GetServices<ISupplierAdapter>()));
builder.Services.AddSingleton<IReadOnlyDictionary<string, IModelProtocol>>(sp =>
    sp.GetServices<IModelProtocol>().ToDictionary(protocol => protocol.Id, StringComparer.Ordinal).AsReadOnly());
builder.Services.AddSingleton<ProviderSettings>();
builder.Services.AddSingleton<ToolSettings>();
builder.Services.AddSingleton<SkillSettings>();
builder.Services.AddSingleton<RegistryPackages>();
builder.Services.AddSingleton<ISkillRegistryAdapter, SkillsShRegistry>();
builder.Services.AddSingleton<ApplicationProfileCatalog>();
builder.Services.AddSingleton<McpSettings>();
using var mcpHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
var mcp = builder.Configuration.GetSection(McpStartupOptions.SectionName).Get<McpStartupOptions>() ?? new();
var mcpEndpoint = mcp.Endpoint;
if (!string.IsNullOrWhiteSpace(mcpEndpoint))
{
    if (!Uri.TryCreate(mcpEndpoint, UriKind.Absolute, out var endpoint) ||
        !(endpoint.Scheme == "https" || endpoint.Scheme == "http" && endpoint.IsLoopback) ||
        endpoint.UserInfo.Length > 0 || endpoint.Fragment.Length > 0)
        throw new InvalidOperationException("MCP requires HTTPS or loopback HTTP.");
    var toolName = mcp.ToolName;
    var timeoutSeconds = mcp.TimeoutSeconds;
    if (string.IsNullOrWhiteSpace(toolName) || timeoutSeconds is < McpStartupOptions.MinimumTimeoutSeconds or > McpStartupOptions.MaximumTimeoutSeconds)
        throw new InvalidOperationException("Configure MCP ToolName and a timeout between 1 and 90 seconds.");
    builder.Services.AddSingleton(await McpReadOnlyTool.DiscoverAsync(mcpHttp, endpoint, toolName,
        TimeSpan.FromSeconds(timeoutSeconds), CancellationToken.None));
}
builder.Services.AddSingleton(sp =>
{
    var settings = sp.GetRequiredService<ProviderSettings>();
    var (providers, models) = settings.Build(settings.Current);
    var options = sp.GetRequiredService<IOptionsMonitor<AgentOptions>>();
    var startupOptions = options.CurrentValue;
    var limits = startupOptions.Concurrency;
    var admission = new TurnAdmission(limits.MaxActiveTurns, limits.DefaultMaxActiveTurnsPerProvider,
        limits.Providers.ToDictionary(provider => provider.Key, provider => provider.Value.MaxActiveTurns));
    var rates = startupOptions.UsageRates;
    if (rates.Any(rate => rate.Input < 0 || rate.Output < 0 || rate.CacheRead < 0 || rate.CacheWrite < 0 ||
        string.IsNullOrWhiteSpace(rate.Currency) || string.IsNullOrWhiteSpace(rate.Version)) ||
        rates.GroupBy(rate => (rate.Provider, rate.Model, rate.EffectiveFrom)).Any(group => group.Count() > 1))
        throw new InvalidOperationException("Invalid or conflicting Agent:UsageRates.");
    var harnessBuilder = new HarnessBuilder()
        .AddModels(providers, models)
        .AddTools(sp.GetRequiredService<ToolSettings>().Build())
        .AddGeneralTools(sp.GetRequiredService<McpSettings>().Tools)
        .AddModule(new ApplicationHarnesses(!string.IsNullOrWhiteSpace(mcpEndpoint)))
        .RequireApproval(call => McpConnection.IsManagedTool(call.Name) || call.Name == WorkspaceTools.CommandToolName ||
            call.Name == WorkspaceTools.EditToolName && options.CurrentValue.Approval.RequireWorkspaceEdit);
    sp.GetRequiredService<ApplicationProfileCatalog>().Configure(harnessBuilder, startupOptions.HarnessProfilesPath,
        builder.Environment.ContentRootPath, models, sp.GetRequiredService<ToolSettings>().Build());
    return harnessBuilder.Build(sp.GetRequiredService<ISessionStore>(), new HarnessOptions
        {
            ModelCalls = sp.GetRequiredService<IModelCallStore>(),
            CallbackIdentityAliases = ApplicationCompositionIdentity.Create(),
            Admission = admission,
            Skills = sp.GetRequiredService<SkillSettings>(),
            WorkspaceTools = sp.GetRequiredService<ToolSettings>().ResolveWorkspace,
            WorkspaceRules = sp.GetRequiredService<ToolSettings>().ResolveWorkspaceRules,
            WorkspaceAvailable = sp.GetRequiredService<ToolSettings>().IsWorkspaceAvailable,
            WorkspaceIdentity = sp.GetRequiredService<ToolSettings>().WorkspaceIdentity,
            Price = call => UsageRate.Estimate(rates, call)
        });
});

await using var app = builder.Build();
try { await app.Services.GetRequiredService<AgentRuntime>().InitializeModelCallsAsync(); }
catch (HarnessProfileException error)
{
    Console.Error.WriteLine(error.Message);
    Environment.ExitCode = 1;
    return;
}
app.UseExceptionHandler();
var frontendDist = Path.GetFullPath("../Web/dist", app.Environment.ContentRootPath);
if (!app.Environment.WebRootFileProvider.GetFileInfo(IndexFile).Exists && Directory.Exists(frontendDist))
{
    app.Environment.WebRootPath = frontendDist;
    app.Environment.WebRootFileProvider = new PhysicalFileProvider(frontendDist);
}
app.UseStaticFiles();
await app.Services.GetRequiredService<McpSettings>().LoadAsync(app.Lifetime.ApplicationStopping);
McpSettings.Map(app);
app.MapAgentApi();
app.MapSkillManagement();
app.MapSkillRegistries();
RegistryPackages.MapRegistryPackages(app);
app.MapUsageApi();
app.MapGet("/settings", () => Results.Redirect(ProvidersSettingsRoute));
app.MapGet("/settings.html", () => Results.Redirect(ProvidersSettingsRoute));
app.MapFallbackToFile("/usage", IndexFile);
app.MapRemoteAgents();
app.MapFallbackToFile("/settings/usage", IndexFile);
app.MapFallbackToFile("/settings/usage/sessions/{session:guid}/runs/{run:guid}", IndexFile);
app.MapFallbackToFile("/", IndexFile);
app.MapFallbackToFile("/sessions/{id:guid}", IndexFile);
app.MapFallbackToFile("/h/{harnessId}", IndexFile);
app.MapFallbackToFile("/h/{harnessId}/sessions/{id:guid}", IndexFile);
app.MapFallbackToFile(ProvidersSettingsRoute, IndexFile);
app.MapFallbackToFile("/settings/tools", IndexFile);
app.MapFallbackToFile("/settings/appearance", IndexFile);
app.MapFallbackToFile("/settings/workspaces", IndexFile);
app.MapFallbackToFile("/settings/skills", IndexFile);
app.MapFallbackToFile("/settings/harnesses", IndexFile);
app.MapFallbackToFile("/settings/workflows", IndexFile);
app.MapFallbackToFile("/settings/providers/new", IndexFile);
app.MapFallbackToFile("/settings/providers/{id}/edit", IndexFile);
_ = app.Services.GetRequiredService<RemoteAgents>();
await app.StartAsync();
await app.WaitForShutdownAsync();

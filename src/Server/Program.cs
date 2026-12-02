using MinGo.Agents.Core;

var builder = WebApplication.CreateBuilder(args);
if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
    builder.WebHost.UseUrls("http://127.0.0.1:5080");

builder.Services.AddProblemDetails();
builder.Services.AddSingleton<HttpClient>();
builder.Services.AddSingleton<ISessionStore>(_ => new FileSessionStore(Path.GetFullPath(
    builder.Configuration["Agent:SessionDirectory"] ?? "data/sessions", builder.Environment.ContentRootPath)));
builder.Services.AddSingleton(sp =>
{
    var providers = new List<IModelProvider> { new DemoProvider() };
    var models = new List<AgentModel> { new("demo", "demo", "本地演示") };
    foreach (var provider in builder.Configuration.GetSection("Agent:Providers").GetChildren())
    {
        if (!Uri.TryCreate(provider["Endpoint"], UriKind.Absolute, out var endpoint)
            || endpoint.Scheme is not ("https" or "http"))
            throw new InvalidOperationException($"Invalid endpoint for provider '{provider.Key}'.");
        var keyVariable = provider["ApiKeyEnvironmentVariable"];
        providers.Add(new OpenAiCompatibleProvider(provider.Key, sp.GetRequiredService<HttpClient>(),
            endpoint, keyVariable is null ? null : Environment.GetEnvironmentVariable(keyVariable)
            ?? throw new InvalidOperationException($"Missing environment variable '{keyVariable}'.")));
        foreach (var model in provider.GetSection("Models").GetChildren())
            models.Add(new AgentModel($"{provider.Key}/{model.Value}", provider.Key,
                model.Value ?? throw new InvalidOperationException("Missing model name.")));
    }
    return new AgentRuntime(sp.GetRequiredService<ISessionStore>(), providers, models);
});

var app = builder.Build();
_ = app.Services.GetRequiredService<AgentRuntime>();
app.UseExceptionHandler();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapAgentApi();
app.Run();

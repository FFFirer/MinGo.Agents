using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MinGo.Agents.Harness;
using MinGo.Agents.Hosting;
using MinGo.Agents.Invocation;

/// <summary>Host-only configuration. Public projections contain neither endpoint nor credentials.</summary>
internal sealed class RemoteAgents : IDisposable
{
    internal sealed class Setting
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Version { get; set; } = "1";
        public string Endpoint { get; set; } = "";
        public string? TokenEnvironment { get; set; }
        public int TimeoutSeconds { get; set; } = 10;
        public bool Query { get; set; }
        public bool Cancel { get; set; }
        public bool Resume { get; set; }
        public bool Approval { get; set; }
        public bool Reconciliation { get; set; }
        public bool Inspection { get; set; }
        public bool ModelCalls { get; set; }
        public bool TaskResults { get; set; }
        public bool IdempotentSubmission { get; set; }
    }
    private readonly List<HttpClient> clients = [];
    public RemoteAgentSessions Sessions { get; }
    public RemoteAgents(IConfiguration configuration, IWebHostEnvironment environment, ISessionStore store, IModelCallStore ledger)
    {
        var registrations = new List<RemoteAgentRegistration>();
        try
        {
            foreach (var item in configuration.GetSection("Agent:RemoteAgents").Get<Setting[]>() ?? [])
            {
                if (item.Id.Length is < 1 or > 80 || item.Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) ||
                    string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > 120 || item.Version.Length is < 1 or > 120 ||
                    item.TimeoutSeconds is < 1 or > 90 || !Uri.TryCreate(item.Endpoint, UriKind.Absolute, out var endpoint) ||
                    !(endpoint.Scheme == "https" || endpoint.Scheme == "http" && endpoint.IsLoopback) ||
                    endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
                    throw new ArgumentException("Invalid Agent:RemoteAgents configuration.");
                var caps = new InvocationCapabilities(false, item.IdempotentSubmission)
                { Query = item.Query, Cancel = item.Cancel, Resume = item.Resume, Approval = item.Approval,
                    Reconciliation = item.Reconciliation, Inspection = item.Inspection, ModelCalls = item.ModelCalls, TaskResults = item.TaskResults };
                var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
                    { BaseAddress = new Uri(item.Endpoint.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(item.TimeoutSeconds) };
                clients.Add(http);
                if (item.TokenEnvironment is not null)
                {
                    var token = Environment.GetEnvironmentVariable(item.TokenEnvironment);
                    if (string.IsNullOrWhiteSpace(token) || token.Length > 4096 || token.Any(char.IsControl))
                        throw new ArgumentException("A remote agent credential environment variable is unavailable.");
                    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }
                // Keep phase-9 identities byte-for-byte when the new optional capability is disabled.
                var capabilityIdentity = JsonSerializer.SerializeToNode(caps)!.AsObject();
                if (!caps.TaskResults) capabilityIdentity.Remove(nameof(InvocationCapabilities.TaskResults));
                var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    { item.Id, item.Version, Endpoint = http.BaseAddress.AbsoluteUri, item.TokenEnvironment, Capabilities = capabilityIdentity }))));
                var client = new InvocationClient(Path.Combine(environment.ContentRootPath, ServerConstants.DataDirectory,
                    "remote-invocations", identity), new HttpInvocationBackend(http, caps));
                registrations.Add(new(new(item.Id, item.Name, item.Version, caps), identity, client));
            }
            Sessions = new(store, ledger, registrations);
        }
        catch { Dispose(); throw; }
    }
    public void Dispose() { foreach (var client in clients) client.Dispose(); }
}

internal static class RemoteAgentApi
{
    private sealed record Turn(Guid OperationId, string Prompt, long Revision);
    private sealed record Command(RemoteRunCommand Operation, long Revision);
    internal static void MapRemoteAgents(this WebApplication app)
    {
        var api = app.MapGroup("/api");
        api.MapGet("/agents", (RemoteAgents agents) => agents.Sessions.Directory);
        var remote = api.MapGroup("/sessions/{id:guid}/remote");
        remote.AddEndpointFilter(async (context, next) =>
        {
            try { return await next(context); }
            catch (KeyNotFoundException) { return Results.NotFound(new { message = "远端会话或运行不存在。" }); }
            catch (Exception error) when (error is SessionRevisionConflictException or RemoteAgentConflictException or SessionBusyException)
            { return Results.Conflict(new { message = "远端状态、会话修订或 Agent 配置已变化，请刷新后确认。" }); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException)
            { return Results.BadRequest(new { message = "此远端 Agent 不支持该操作，或请求与核对依据无效。" }); }
            catch (Exception error) when (error is IOException or HttpRequestException or InvalidOperationException)
            { return Results.Problem(statusCode: 503, detail: "远端状态暂时无法保存或读取。请刷新状态，不要重新派发。必要时人工核对。"); }
        });
        remote.MapPost("/turns", async (Guid id, Turn input, RemoteAgents agents, CancellationToken ct) =>
            Results.Ok((await agents.Sessions.SubmitAsync(id, input.OperationId, input.Prompt, input.Revision, ct)).ForPublicView()));
        remote.MapPost("/runs/{runId:guid}/refresh", async (Guid id, Guid runId, RemoteAgents agents, CancellationToken ct) =>
            Results.Ok((await agents.Sessions.RefreshAsync(id, runId, ct)).ForPublicView()));
        remote.MapPost("/runs/{runId:guid}/commands", async (Guid id, Guid runId, Command input, RemoteAgents agents, CancellationToken ct) =>
            Results.Ok((await agents.Sessions.CommandAsync(id, runId, input.Operation, input.Revision, ct)).ForPublicView()));
        remote.MapPost("/runs/{runId:guid}/resolution", async (Guid id, Guid runId, RemoteRunResolution input, RemoteAgents agents, CancellationToken ct) =>
            Results.Ok((await agents.Sessions.ResolveAsync(id, runId, input, ct)).ForPublicView()));
    }
}

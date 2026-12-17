using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

internal interface ISkillRegistryAdapter
{
    string Id { get; }
    bool SupportsPagination { get; }
    bool SupportsFixedVersion { get; }
    Task<IResult> SearchAsync(string? query, string? cursor, CancellationToken ct);
    Task<IResult> GetAsync(string? itemId, CancellationToken ct);
}

internal sealed class SkillsShRegistry(IConfiguration config, HttpClient http) : ISkillRegistryAdapter
{
    public string Id => "skills-sh";
    public bool SupportsPagination => false;
    public bool SupportsFixedVersion => false;
    public Task<IResult> SearchAsync(string? query, string? cursor, CancellationToken ct) => RegistryApi.Request(Id, query, cursor, false, config, http, ct);
    public Task<IResult> GetAsync(string? itemId, CancellationToken ct) => RegistryApi.Request(Id, itemId, null, true, config, http, ct);
}

internal static class RegistryApi
{
    private sealed class RateLimitResult(int seconds) : IResult, IStatusCodeHttpResult
    {
        public int? StatusCode => 429;
        public Task ExecuteAsync(HttpContext context)
        {
            context.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Json(new { code = "registry_rate_limited", retryAfter = seconds }, statusCode: 429).ExecuteAsync(context);
        }
    }
    internal static void MapSkillRegistries(this WebApplication app)
    {
        var group = app.MapGroup("/api/skill-registries");
        group.AddEndpointFilter(async (context, next) =>
        {
            if (!SettingsAccess.Allowed(context.HttpContext)) return Error(403, "skill_management_forbidden");
            if (!context.HttpContext.RequestServices.GetRequiredService<SkillSettings>().Enabled) return Error(403, "skills_disabled");
            return await next(context);
        });
        group.MapGet("", (IConfiguration config) => Results.Ok(Enabled(config)
            ? new[] { new { id = "skills-sh", name = "skills.sh", capabilities = new { search = true, detail = true, fetch = false, pagination = false } } }
            : []));
        group.MapGet("/{registryId}/search", (string registryId, string? q, string? cursor, ISkillRegistryAdapter registry, CancellationToken ct) =>
            registryId == registry.Id ? registry.SearchAsync(q, cursor, ct) : Task.FromResult(Error(404, "registry_not_found")));
        group.MapGet("/{registryId}/items", (string registryId, string? itemId, ISkillRegistryAdapter registry, CancellationToken ct) =>
            registryId == registry.Id ? registry.GetAsync(itemId, ct) : Task.FromResult(Error(404, "registry_not_found")));
    }
    private static bool Enabled(IConfiguration config) => config.GetValue<bool>("SkillRegistry:SkillsSh:Enabled");
    internal static async Task<IResult> Request(string id, string? value, string? cursor, bool detail, IConfiguration config, HttpClient http, CancellationToken ct)
    {
        if (!Enabled(config) || id != "skills-sh") return Error(404, "registry_not_found");
        if (string.IsNullOrWhiteSpace(value) || value.Length > 200 || (!detail && (value.Trim().Length < 2 || !string.IsNullOrEmpty(cursor)))) return Error(400, "registry_invalid_query");
        var parts = value.Split('/');
        if (detail && (parts.Length is < 2 or > 3 || parts.Any(p => p.Length == 0 || p is "." or ".." || p.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))))) return Error(400, "registry_invalid_item");
        var path = detail ? "api/v1/skills/" + string.Join('/', parts.Select(Uri.EscapeDataString)) : "api/v1/skills/search?q=" + Uri.EscapeDataString(value.Trim()) + "&limit=50";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri("https://skills.sh/"), path));
        var env = config["SkillRegistry:SkillsSh:TokenEnvironmentVariable"];
        var token = string.IsNullOrWhiteSpace(env) ? null : Environment.GetEnvironmentVariable(env);
        if (!string.IsNullOrWhiteSpace(token)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.TooManyRequests && response.Headers.RetryAfter is { } retry)
            {
                var delay = retry.Delta ?? (retry.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null);
                if (delay is { } retryDelay) return new RateLimitResult((int)Math.Clamp(Math.Ceiling(retryDelay.TotalSeconds), 0, 3600));
            }
            if (!response.IsSuccessStatusCode) return response.StatusCode switch {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => Error(502, "registry_auth_failed"),
                HttpStatusCode.TooManyRequests => Error(429, "registry_rate_limited"),
                HttpStatusCode.NotFound => Error(404, "registry_item_not_found"),
                _ => Error(502, "registry_unavailable") };
            if (response.Content.Headers.ContentLength > 2 * 1024 * 1024) return Error(502, "registry_response_too_large");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var bytes = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(bytes, timeout.Token)) > 0) {
                if (buffer.Length + read > 2 * 1024 * 1024) return Error(502, "registry_response_too_large");
                buffer.Write(bytes, 0, read);
            }
            buffer.Position = 0;
            using var json = await JsonDocument.ParseAsync(buffer, cancellationToken: timeout.Token);
            var root = json.RootElement;
            if (detail)
            {
                if (root.GetProperty("id").GetString() != value) return Error(502, "registry_invalid_response");
                return Results.Ok(new { id = value, source = root.GetProperty("source").GetString(), slug = root.GetProperty("slug").GetString(), installs = root.GetProperty("installs").GetInt64(), url = "https://skills.sh/" + string.Join('/', parts.Select(Uri.EscapeDataString)) });
            }
            var items = root.GetProperty("data").EnumerateArray().Select(item => {
                var itemId = item.GetProperty("id").GetString() ?? throw new JsonException();
                var segments = itemId.Split('/');
                if (segments.Length is < 2 or > 3 || segments.Any(p => p.Length is < 1 or > 100 || p is "." or ".." || p.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))) throw new JsonException();
                return new { id = itemId, name = item.GetProperty("name").GetString(), source = item.GetProperty("source").GetString(), installs = item.GetProperty("installs").GetInt64(), url = "https://skills.sh/" + string.Join('/', segments.Select(Uri.EscapeDataString)) };
            }).ToArray();
            if (items.Length > 200) return Error(502, "registry_invalid_response");
            return Results.Ok(new { items, nextCursor = (string?)null });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Error(504, "registry_timeout"); }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { return Error(502, "registry_unavailable"); }
    }
    private static IResult Error(int status, string code) => Results.Json(new { code, message = "远程技能目录不可用或请求无效。" }, statusCode: status);
}

using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using MinGo.Agents.Core;

internal static class HarnessTools
{
    public static IEnumerable<AgentTool> Create(IConfiguration config, HttpClient http)
    {
        var searchKey = config["Research:BraveApiKey"];
        if (!string.IsNullOrWhiteSpace(searchKey))
            yield return Tool("web_search", "Search the public web for source URLs and excerpts.",
                async (args, ct) =>
                {
                    var query = Arg(args, "query");
                    if (query.Length > 400) throw new ArgumentException();
                    using var request = new HttpRequestMessage(HttpMethod.Get,
                        "https://api.search.brave.com/res/v1/web/search?count=5&text_decorations=false&q=" + Uri.EscapeDataString(query));
                    request.Headers.Add("X-Subscription-Token", searchKey);
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                    response.EnsureSuccessStatusCode();
                    using var document = JsonDocument.Parse(await ReadAsync(response.Content, 256_000, ct));
                    var results = document.RootElement.TryGetProperty("web", out var web) &&
                        web.TryGetProperty("results", out var items)
                        ? items.EnumerateArray().Take(5).Select(item => new
                        {
                            title = item.GetProperty("title").GetString(),
                            url = item.GetProperty("url").GetString(),
                            excerpt = item.GetProperty("description").GetString()
                        }).ToArray()
                        : [];
                    return JsonSerializer.Serialize(results);
                }, "query");

        var hosts = config.GetSection("Research:AllowedHosts").Get<string[]>() ?? [];
        if (hosts.Length > 0)
            yield return Tool("web_fetch", "Read text from an HTTPS source on a configured host.",
                async (args, ct) =>
                {
                    if (!Uri.TryCreate(Arg(args, "url"), UriKind.Absolute, out var url) ||
                        url.Scheme != "https" || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
                        !hosts.Contains(url.IdnHost, StringComparer.OrdinalIgnoreCase))
                        throw new ArgumentException();
                    using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                    response.EnsureSuccessStatusCode();
                    var media = response.Content.Headers.ContentType?.MediaType;
                    if (media is not ("text/plain" or "text/html" or "text/markdown"))
                        throw new ArgumentException();
                    var body = await ReadAsync(response.Content, 512_000, ct);
                    if (media == "text/html")
                    {
                        body = Regex.Replace(body, @"<(script|style)\b[^>]*>[\s\S]*?</\1\s*>", " ",
                            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
                        body = WebUtility.HtmlDecode(Regex.Replace(body, "<[^>]+>", " ",
                            RegexOptions.None, TimeSpan.FromSeconds(1)));
                        body = Regex.Replace(body, @"\s+", " ");
                    }
                    return JsonSerializer.Serialize(new { url = url.AbsoluteUri, text = body[..Math.Min(body.Length, 16_000)], truncated = body.Length > 16_000 });
                }, "url");

    }

    private static async Task<string> ReadAsync(HttpContent content, int limit, CancellationToken ct)
    {
        using var reader = new StreamReader(await content.ReadAsStreamAsync(ct));
        var buffer = new char[limit + 1];
        var count = await reader.ReadBlockAsync(buffer, ct);
        if (count > limit) throw new InvalidDataException();
        return new string(buffer, 0, count);
    }

    internal static string Arg(JsonElement args, string name, bool allowEmpty = false) =>
        args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { } text && (allowEmpty || !string.IsNullOrWhiteSpace(text))
            ? text
            : throw new ArgumentException();

    internal static AgentTool Tool(string name, string description,
        Func<JsonElement, CancellationToken, ValueTask<string>> execute, params string[] parameters) =>
        new(new(name, description, JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = parameters.ToDictionary(parameter => parameter, _ => new { type = "string" }),
            required = parameters,
            additionalProperties = false
        })), execute);
}

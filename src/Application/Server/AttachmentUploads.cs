using MinGo.Agents.Core;
internal static class AttachmentUploads
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (AgentAttachment File, DateTimeOffset Time, int Size)> Files = [];
    private static void Purge() { foreach (var id in Files.Where(x => x.Value.Time < DateTimeOffset.UtcNow.AddMinutes(-30)).Select(x => x.Key).ToArray()) Files.Remove(id); }
    public static AgentAttachment[] Resolve(string[]? ids)
    {
        if (ids is null) return [];
        if (ids.Length > 10 || ids.Distinct().Count() != ids.Length) throw new ArgumentException("每条消息最多 10 个不同附件。");
        lock (Gate) { Purge(); return ids.Select(id => Files.TryGetValue(id, out var item) ? item.File : throw new ArgumentException("附件已过期，请重新上传。")).ToArray(); }
    }
    public static void Map(RouteGroupBuilder api) => api.MapPost("/attachments", async (string name, HttpRequest request, CancellationToken ct) =>
    {
        if (request.ContentLength > 5 * 1024 * 1024) return Results.StatusCode(413);
        using var data = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await request.Body.ReadAsync(buffer, ct)) > 0) { if (data.Length + count > 5 * 1024 * 1024) return Results.StatusCode(413); data.Write(buffer, 0, count); }
        try {
            var file = AgentAttachment.FromBytes(name, data.ToArray());
            var id = Guid.NewGuid().ToString("N");
            lock (Gate) { Purge(); if (Files.Count >= 256 || Files.Values.Sum(x => (long)x.Size) + data.Length > 64 * 1024 * 1024) return Results.StatusCode(429); Files[id] = (file, DateTimeOffset.UtcNow, (int)data.Length); }
            return Results.Ok(new { id, file.Name, file.MediaType, size = data.Length });
        } catch (Exception error) when (error is ArgumentException or System.Text.DecoderFallbackException) { return Results.BadRequest(new { message = "请选择有效的图片、PDF 或 UTF-8 文本（单文件最多 5 MB）。" }); }
    });
}

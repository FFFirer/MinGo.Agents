using MinGo.Agents.Harness;
using MinGo.Agents.Hosting;

internal static class UsageApi
{
    public static void MapUsageApi(this WebApplication app)
    {
        app.MapGet("/api/sessions/{sessionId:guid}/runs/{runId:guid}",
            async (Guid sessionId, Guid runId, SessionQueries queries, CancellationToken ct) =>
                await queries.GetRunAsync(sessionId, runId, ct) is { } run
                    ? Results.Ok(run.ForPublicView()) : Results.NotFound());
        app.MapGet("/api/usage", QueryAsync);
        app.MapGet("/api/usage/calls/{callId:guid}", async (Guid callId, SessionQueries queries, CancellationToken ct) =>
            (await queries.ReadModelCallsAsync(null, ct)).FirstOrDefault(entry => entry.Call.Id == callId) is { } entry
                ? Results.Ok(entry) : Results.NotFound());
    }

    private static async Task<IResult> QueryAsync(DateTimeOffset? from, DateTimeOffset? to, string? model,
        string? provider, Guid? sessionId, string? timeZone, string? bucket, int? offset, UsageQueries queries, CancellationToken ct)
    {
        var start = from ?? DateTimeOffset.UtcNow.AddDays(-7);
        var end = to ?? DateTimeOffset.UtcNow;
        if (start >= end || offset < 0 || bucket is not (null or "hour" or "day" or "week"))
            return Results.BadRequest(new { message = "无效的时间范围、分桶或分页。" });
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(timeZone ?? "UTC", out var zone))
            return Results.BadRequest(new { message = "无效的时区。" });
        return Results.Ok(await queries.QueryAsync(start, end, model, provider, sessionId, zone, bucket, offset ?? 0, ct));
    }
}

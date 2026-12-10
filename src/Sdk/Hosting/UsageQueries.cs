using MinGo.Agents.Core;
using MinGo.Agents.Harness;

namespace MinGo.Agents.Hosting;

public sealed class UsageQueries(SessionQueries sessionsQuery)
{
    private sealed record CallRow(Guid SessionId, Guid? RunId, ModelCall Call, Guid? ContextOperationId = null);
    private sealed record ToolRow(Guid SessionId, Guid RunId, ToolExecution Tool, ModelCall? Source);

    public async Task<object> QueryAsync(DateTimeOffset start, DateTimeOffset end, string? model,
        string? provider, Guid? sessionId, TimeZoneInfo zone, string? bucket, int offset, CancellationToken ct)
    {
        var sessions = await sessionsQuery.ReadUsageAsync(sessionId, ct);
        var sessionById = sessions.ToDictionary(session => session.Id);
        var runs = sessions
            .SelectMany(session => session.Runs.Select(run => (session.Id, Run: run))).ToArray();
        var calls = (await sessionsQuery.ReadModelCallsAsync(sessionId, ct))
            .Select(entry => new CallRow(entry.SessionId, entry.RunId, entry.Call, entry.ContextOperationId))
            .Where(row => InRange(row.Call.StartedAt) && Matches(row.Call)).OrderByDescending(row => row.Call.StartedAt)
            .ThenBy(row => row.Call.Id).ToArray();
        var tools = runs.SelectMany(row => row.Run.Tools.Select(tool => new ToolRow(row.Id, row.Run.Id,
                tool, row.Run.ModelCalls.FirstOrDefault(call => call.Id == tool.SourceModelCallId))))
            .Where(row => (row.Tool.StartedAt ?? row.Source?.StartedAt) is { } at && InRange(at) &&
                (row.Source is { } source ? Matches(source) : string.IsNullOrEmpty(model) && string.IsNullOrEmpty(provider)))
            .OrderByDescending(row => row.Tool.StartedAt ?? row.Source?.StartedAt).ThenBy(row => row.RunId)
            .ThenBy(row => row.Tool.Call.Id).ToArray();
        return new
        {
            summary = Summarize(calls),
            trend = calls.GroupBy(row => Bucket(row.Call.StartedAt)).OrderBy(group => group.Key)
                .Select(group => new { key = group.Key, usage = Summarize(group) }),
            models = calls.GroupBy(row => (row.Call.Provider, Model: Model(row.Call)))
                .Select(group => new { group.Key.Provider, group.Key.Model, usage = Summarize(group) }),
            sessions = calls.GroupBy(row => row.SessionId).Select(group => new
            {
                id = group.Key, harnessId = sessionById.GetValueOrDefault(group.Key)?.HarnessId,
                title = sessionById.GetValueOrDefault(group.Key)?.Title ?? "已删除的会话", usage = Summarize(group)
            }),
            tools = tools.GroupBy(row => row.Tool.Call.Name).Select(group => new
            {
                name = group.Key,
                proposed = group.Count(),
                executed = group.Count(row => row.Tool.StartedAt is not null),
                outcomes = group.GroupBy(row => row.Tool.Status).ToDictionary(status => status.Key, status => status.Count()),
                p50Ms = Percentile(ToolDurations(group), .50),
                p95Ms = Percentile(ToolDurations(group), .95)
            }),
            callCount = calls.Length,
            remoteUsageUnknownRuns = runs.Count(row => row.Run.Remote is { UsageReported: false }),
            toolCount = tools.Length,
            calls = calls.Skip(offset).Take(100).Select(row => new
            {
                row.SessionId, row.RunId, row.Call, row.ContextOperationId,
                hasRun = runs.Any(run => run.Id == row.SessionId && run.Run.Id == row.RunId)
            }),
            executions = tools.Skip(offset).Take(100).Select(row => new
            {
                row.SessionId, row.RunId, row.Tool.Round, row.Tool.Status, row.Tool.StartedAt,
                row.Tool.EndedAt, name = row.Tool.Call.Name, id = row.Tool.Call.Id
            })
        };

        bool InRange(DateTimeOffset at) => at >= start && at < end;
        bool Matches(ModelCall call) => (string.IsNullOrEmpty(model) || Model(call) == model) &&
            (string.IsNullOrEmpty(provider) || call.Provider == provider);
        string Bucket(DateTimeOffset at)
        {
            var local = TimeZoneInfo.ConvertTime(at, zone);
            if (bucket == "hour") return local.ToString("yyyy-MM-dd HH:00 zzz");
            var day = local.Date;
            if (bucket == "week") day = day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
            return day.ToString("yyyy-MM-dd");
        }
    }

    private static string Model(ModelCall call) => call.ResponseModel ?? call.RequestedModel;

    private static object Summarize(IEnumerable<CallRow> source)
    {
        var rows = source.ToArray();
        var cache = rows.Where(row => row.Call.Usage is { Input: > 0, CacheRead: not null }).ToArray();
        var durations = rows.Where(row => row.Call.EndedAt is not null && (row.Call.DurationMs is not null || row.Call.Status != "interrupted"))
            .Select(row => row.Call.DurationMs ?? (row.Call.EndedAt!.Value - row.Call.StartedAt).TotalMilliseconds);
        return new
        {
            requests = rows.Length,
            runs = rows.Where(row => row.RunId is not null).Select(row => row.RunId).Distinct().Count(),
            compactions = rows.Select(row => row.ContextOperationId).OfType<Guid>().Distinct().Count(),
            input = rows.Sum(row => row.Call.Usage?.Input ?? 0),
            output = rows.Sum(row => row.Call.Usage?.Output ?? 0),
            cacheRead = rows.Sum(row => row.Call.Usage?.CacheRead ?? 0),
            cacheWrite = rows.Sum(row => row.Call.Usage?.CacheWrite ?? 0),
            reasoning = rows.Sum(row => row.Call.Usage?.Reasoning ?? 0),
            cacheSamples = cache.Length,
            cacheHitRate = cache.Length == 0 ? (double?)null :
                (double)cache.Sum(row => row.Call.Usage!.CacheRead!.Value) / cache.Sum(row => row.Call.Usage!.Input!.Value),
            incomplete = rows.Count(row => row.Call.Usage is not { Input: not null, Output: not null }),
            unpriced = rows.Count(row => row.Call.Cost is null),
            cost = rows.Where(row => row.Call.Cost is not null).GroupBy(row => row.Call.Cost!.Currency)
                .ToDictionary(group => group.Key, group => group.Sum(row => row.Call.Cost!.Amount)),
            outcomes = rows.GroupBy(row => row.Call.Status).ToDictionary(group => group.Key, group => group.Count()),
            p50Ms = Percentile(durations, .50),
            p95Ms = Percentile(durations, .95),
            firstOutputP95Ms = Percentile(rows.Select(row => row.Call.FirstOutputMs).OfType<double>(), .95)
        };
    }

    private static IEnumerable<double> ToolDurations(IEnumerable<ToolRow> rows) =>
        rows.Where(row => row.Tool.StartedAt is not null && row.Tool.EndedAt is not null)
            .Select(row => (row.Tool.EndedAt!.Value - row.Tool.StartedAt!.Value).TotalMilliseconds);

    private static double? Percentile(IEnumerable<double> values, double rank)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? null : sorted[(int)Math.Ceiling(sorted.Length * rank) - 1];
    }
}

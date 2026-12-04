using MinGo.Agents.Core;

internal sealed record UsageRate(string Provider, string Model, string Currency, string Version,
    DateTimeOffset EffectiveFrom, decimal Input, decimal Output, decimal? CacheRead = null, decimal? CacheWrite = null)
{
    public static ModelCost? Estimate(IEnumerable<UsageRate> rates, ModelCall call)
    {
        if (call.Usage is not { Input: long input, Output: long output }) return null;
        var rate = rates.Where(rate => rate.Provider == call.Provider &&
                rate.Model == (call.ResponseModel ?? call.RequestedModel) && rate.EffectiveFrom <= call.StartedAt)
            .OrderByDescending(rate => rate.EffectiveFrom).FirstOrDefault();
        if (rate is null) return null;
        var read = call.Usage.CacheRead ?? 0;
        var write = call.Usage.CacheWrite ?? 0;
        if (read > input || write > input - read ||
            (rate.CacheRead is not null && call.Usage.CacheRead is null) ||
            (rate.CacheWrite is not null && call.Usage.CacheWrite is null) ||
            (read > 0 && rate.CacheRead is null) || (write > 0 && rate.CacheWrite is null))
            return null;
        var amount = ((input - read - write) * rate.Input + output * rate.Output +
            read * (rate.CacheRead ?? 0) + write * (rate.CacheWrite ?? 0)) / 1_000_000m;
        return new ModelCost(amount, rate.Currency, rate.Version);
    }
}

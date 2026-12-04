namespace MinGo.Agents.Harness;

public sealed class TurnAdmission
{
    private readonly object gate = new();
    private readonly Dictionary<string, int> activeByProvider = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> providerLimits;
    private readonly int globalLimit;
    private readonly int defaultProviderLimit;
    private int active;

    public TurnAdmission(int globalLimit, int defaultProviderLimit, IReadOnlyDictionary<string, int> providerLimits)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(globalLimit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(defaultProviderLimit);
        foreach (var limit in providerLimits.Values)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        this.globalLimit = globalLimit;
        this.defaultProviderLimit = defaultProviderLimit;
        this.providerLimits = new(providerLimits, StringComparer.OrdinalIgnoreCase);
    }

    internal void Enter(string provider)
    {
        lock (gate)
        {
            if (active >= globalLimit) throw new TurnCapacityException("global_capacity");
            var count = activeByProvider.GetValueOrDefault(provider);
            if (count >= providerLimits.GetValueOrDefault(provider, defaultProviderLimit))
                throw new TurnCapacityException("provider_capacity");
            activeByProvider[provider] = count + 1;
            active++;
        }
    }

    internal void Exit(string provider)
    {
        lock (gate)
        {
            active--;
            if (activeByProvider[provider] == 1) activeByProvider.Remove(provider);
            else activeByProvider[provider]--;
        }
    }
}

public sealed class TurnCapacityException(string code) : Exception("Turn capacity exhausted.")
{
    public string Code { get; } = code;
}

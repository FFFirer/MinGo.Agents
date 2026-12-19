using MinGo.Agents.Core;
using MinGo.Agents.Harness;

internal static class ServerCompositionContracts
{
    private static void Check(bool value, string message) { Xunit.Assert.True(value, message); }
    private static void Reject<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        catch (Exception error) { throw new Exception($"{message}: expected {typeof(T).Name}, got {error.GetType().Name}."); }
        throw new Exception($"{message}: expected {typeof(T).Name}.");
    }

    public static void Verify()
    {
        var started = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var valid = new[]
        {
            new UsageRate("provider", "model", "USD", "v1", started, 1m, 2m),
            new UsageRate("provider", "model", "USD", "v2", started.AddDays(1), 2m, 4m)
        };
        Check(RuntimeComposition.ValidateUsageRates(valid).Length == 2, "Valid usage rates were rejected.");
        Reject<InvalidOperationException>(() => RuntimeComposition.ValidateUsageRates(
            [new UsageRate("provider", "model", "USD", "v1", started, -1m, 2m)]), "Negative rate");
        Reject<InvalidOperationException>(() => RuntimeComposition.ValidateUsageRates(
            [new UsageRate("provider", "model", "", "v1", started, 1m, 2m)]), "Missing currency");
        Reject<InvalidOperationException>(() => RuntimeComposition.ValidateUsageRates(
            [valid[0], new UsageRate("provider", "model", "EUR", "v2", started, 1m, 2m)]), "Conflicting effective time");

        var limits = new AgentOptions.ConcurrencyOptions
        {
            MaxActiveTurns = 2,
            DefaultMaxActiveTurnsPerProvider = 1,
            Providers = { ["custom"] = new() { MaxActiveTurns = 2 } }
        };
        var admission = RuntimeComposition.CreateAdmission(limits);
        admission.Enter("custom");
        admission.Enter("custom");
        var global = Expect<TurnCapacityException>(() => admission.Enter("other"));
        Check(global.Code == "global_capacity", "Global admission limit was not enforced.");
        admission.Exit("custom");
        admission.Exit("custom");
        admission.Enter("other");
        var provider = Expect<TurnCapacityException>(() => admission.Enter("other"));
        Check(provider.Code == "provider_capacity", "Provider admission limit was not enforced.");
        admission.Exit("other");
        Console.WriteLine("Server composition: usage-rate validation and admission policy passed.");
    }

    private static T Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T error) { return error; }
        Xunit.Assert.Fail($"Expected {typeof(T).Name}.");
        throw new InvalidOperationException("Unreachable.");
    }
}

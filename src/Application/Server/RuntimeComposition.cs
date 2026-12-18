using Microsoft.Extensions.Options;
using MinGo.Agents.Core;
using MinGo.Agents.Harness;
using MinGo.Agents.Tools;

/// <summary>Runtime assembly for the server: admission policy, usage rates, approval policy and profile wiring.</summary>
internal static class RuntimeComposition
{
    public static AgentRuntime Build(IServiceProvider services, string contentRoot, string? mcpEndpoint)
    {
        var settings = services.GetRequiredService<ProviderSettings>();
        var (providers, models) = settings.Build(settings.Current);
        var options = services.GetRequiredService<IOptionsMonitor<AgentOptions>>();
        var startupOptions = options.CurrentValue;
        var admission = CreateAdmission(startupOptions.Concurrency);
        var rates = ValidateUsageRates(startupOptions.UsageRates);
        var harnessBuilder = new HarnessBuilder()
            .AddModels(providers, models)
            .AddTools(services.GetRequiredService<ToolSettings>().Build())
            .AddGeneralTools(new HarnessComponent("server.mcp.general-tools", "1"), services.GetRequiredService<McpSettings>().Tools)
            .AddModule(new ApplicationHarnesses(!string.IsNullOrWhiteSpace(mcpEndpoint)))
            .RequireApproval(new HarnessComponent("server.approval-policy", "1"),
                call => McpConnection.IsManagedTool(call.Name) || call.Name == WorkspaceTools.CommandToolName ||
                    call.Name == WorkspaceTools.EditToolName && options.CurrentValue.Approval.RequireWorkspaceEdit);
        services.GetRequiredService<ApplicationProfileCatalog>().Configure(harnessBuilder, startupOptions.HarnessProfilesPath,
            contentRoot, models, services.GetRequiredService<ToolSettings>().Build());
        return harnessBuilder.Build(services.GetRequiredService<ISessionStore>(), new HarnessOptions
        {
            ModelCalls = services.GetRequiredService<IModelCallStore>(),
            Admission = admission,
            Skills = services.GetRequiredService<SkillSettings>(),
            WorkspaceTools = services.GetRequiredService<ToolSettings>().ResolveWorkspace,
            WorkspaceToolsComponent = new HarnessComponent("server.workspace-tools", "1"),
            WorkspaceRules = services.GetRequiredService<ToolSettings>().ResolveWorkspaceRules,
            WorkspaceAvailable = services.GetRequiredService<ToolSettings>().IsWorkspaceAvailable,
            WorkspaceIdentity = services.GetRequiredService<ToolSettings>().WorkspaceIdentity,
            Price = call => UsageRate.Estimate(rates, call)
        });
    }

    internal static TurnAdmission CreateAdmission(AgentOptions.ConcurrencyOptions limits) =>
        new(limits.MaxActiveTurns, limits.DefaultMaxActiveTurnsPerProvider,
            limits.Providers.ToDictionary(provider => provider.Key, provider => provider.Value.MaxActiveTurns));

    internal static UsageRate[] ValidateUsageRates(UsageRate[] rates)
    {
        if (rates.Any(rate => rate.Input < 0 || rate.Output < 0 || rate.CacheRead < 0 || rate.CacheWrite < 0 ||
            string.IsNullOrWhiteSpace(rate.Currency) || string.IsNullOrWhiteSpace(rate.Version)) ||
            rates.GroupBy(rate => (rate.Provider, rate.Model, rate.EffectiveFrom)).Any(group => group.Count() > 1))
            throw new InvalidOperationException("Invalid or conflicting Agent:UsageRates.");
        return rates;
    }
}

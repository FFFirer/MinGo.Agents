using MinGo.Agents.Harness;
using Xunit;

public sealed class CoreContractTests
{
    private static async Task WithTempAsync(Func<string, Task> test)
    {
        var directory = Directory.CreateTempSubdirectory("mingo-xunit-").FullName;
        try { await test(directory); }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact] public Task Extensions() => ExtensionContracts.VerifyAsync();
    [Fact] public Task ProviderExpansionDashScope() => ProviderExpansionContracts.DashScopeAsync();
    [Fact] public Task ProviderExpansionCatalog() => ProviderExpansionContracts.CatalogAsync();
    [Fact] public Task ChatClient() => ChatClientContracts.VerifyAsync();
    [Fact] public Task ExtensionsAIBridge() => ExtensionsAIBridgeContracts.VerifyAsync();
    [Fact] public Task Context() => ContextContracts.VerifyAsync();
    [Fact] public Task SessionContext() => SessionContextContracts.VerifyAsync();
    [Fact] public Task Multimodal() => MultimodalContracts.VerifyAsync();
    [Fact] public Task Refactoring() => RefactoringContracts.VerifyAsync();
    [Fact] public Task SessionMutation() => SessionMutationContracts.VerifyAsync();
    [Fact] public Task Semantics() => SemanticsContracts.VerifyAsync();
    [Fact] public Task CompositionIdentity() => CompositionIdentityContracts.VerifyAsync();
    [Fact] public Task RuntimeRegistration() => RuntimeRegistrationContracts.VerifyAsync();
    [Fact] public Task Supplier() => SupplierContracts.VerifyAsync();
    [Fact] public Task ToolSemantics() => ToolSemanticsContracts.VerifyAsync();
    [Fact] public void ServerComposition() => ServerCompositionContracts.Verify();
    [Fact] public void RunTransition() => RunTransitionContracts.Verify();
    [Fact] public Task Composition() => CompositionContracts.VerifyAsync();
    [Fact] public Task Policy() => PolicyContracts.VerifyAsync();
    [Fact] public Task Reconciliation() => ReconciliationContracts.VerifyAsync();
    [Fact] public Task ModelCallLedger() => ModelCallLedgerContracts.VerifyAsync();
    [Fact] public Task Profile() => ProfileContracts.VerifyAsync();
    [Fact] public Task Workspace() => WorkspaceContracts.VerifyAsync();
    [Fact] public Task Skill() => SkillContracts.VerifyAsync();
    [Fact] public Task RemoteAgent() => RemoteAgentContracts.VerifyAsync();
    [Fact] public Task WorkflowTask() => WorkflowTaskContracts.VerifyAsync();
    [Fact] public Task Invocation() => WithTempAsync(InvocationContracts.VerifyAsync);
    [Fact] public Task Workflow() => WithTempAsync(directory => WorkflowContracts.VerifyAsync(Path.Combine(directory, "workflow")));

    [Fact] public Task InlineLoop() => InlineContracts.LoopAsync();
    [Fact] public Task InlineHosting() => InlineContracts.HostingAsync();
    [Fact] public Task InlineLegacyJson() => WithTempAsync(InlineContracts.LegacyJsonAsync);
    [Fact] public Task InlineSqliteImport() => WithTempAsync(InlineContracts.SqliteImportAsync);
    [Fact] public Task InlineComposition() => WithTempAsync(InlineContracts.CompositionAsync);

    [Theory]
    [InlineData("memory")]
    [InlineData("JSON")]
    [InlineData("SQLite")]
    public Task InlineHarnessStorage(string backend) => WithTempAsync(async directory =>
    {
        var memory = new InMemorySessionStore();
        var fileSessions = new SemaphoreSlim(1);
        await InlineContracts.VerifyHarnessContractsAsync(backend, backend switch
        {
            "memory" => () => memory,
            "JSON" => () => new FileSessionStore(directory, fileSessions),
            _ => () => new SqliteSessionStore(Path.Combine(directory, "contracts.db"))
        });
    });
}

internal static class ContractSuites
{
    public static async Task RunAllAsync()
    {
        await ExtensionContracts.VerifyAsync();
        await ProviderExpansionContracts.DashScopeAsync();
        await ProviderExpansionContracts.CatalogAsync();
        await ChatClientContracts.VerifyAsync();
        await ExtensionsAIBridgeContracts.VerifyAsync();
        await ContextContracts.VerifyAsync();
        await SessionContextContracts.VerifyAsync();
        await MultimodalContracts.VerifyAsync();
        await RefactoringContracts.VerifyAsync();
        await SessionMutationContracts.VerifyAsync();
        await SemanticsContracts.VerifyAsync();
        await CompositionIdentityContracts.VerifyAsync();
        await RuntimeRegistrationContracts.VerifyAsync();
        await SupplierContracts.VerifyAsync();
        await ToolSemanticsContracts.VerifyAsync();
        ServerCompositionContracts.Verify();
        await CompositionContracts.VerifyAsync();
        RunTransitionContracts.Verify();
        await PolicyContracts.VerifyAsync();
        await ReconciliationContracts.VerifyAsync();
        await ModelCallLedgerContracts.VerifyAsync();
        await ProfileContracts.VerifyAsync();
        await WorkspaceContracts.VerifyAsync();
        await SkillContracts.VerifyAsync();
        await RemoteAgentContracts.VerifyAsync();
        await WorkflowTaskContracts.VerifyAsync();
        await InlineContracts.RunAllAsync();
    }
}

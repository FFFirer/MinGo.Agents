using MinGo.Agents.Core;
using MinGo.Agents.Harness;
using MinGo.Agents.Hosting;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args is ["telemetry-probe", var telemetryEndpoint, var telemetryMode])
            {
                await TelemetryContracts.ProbeAsync(telemetryEndpoint, telemetryMode);
                return 0;
            }
            if (args is ["sqlite-crash", var crashDatabase])
            {
                _ = new SqliteSessionStore(crashDatabase);
                using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                    new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = crashDatabase }.ToString());
                connection.Open();
                using var transaction = connection.BeginTransaction();
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM sessions";
                command.ExecuteNonQuery();
                Console.WriteLine("transaction-open");
                Console.Out.Flush();
                await Task.Delay(Timeout.Infinite);
                return 0;
            }
            if (args is ["reconciliation-child", var step, var backend, var root])
            {
                await ReconciliationContracts.RunChildAsync(step, backend, root);
                return 0;
            }
            if (args is ["ledger-child", var ledgerBackend, var ledgerRoot])
            {
                await ModelCallLedgerContracts.RunChildAsync(ledgerBackend, ledgerRoot);
                return 0;
            }
            if (args is ["--remote-only"])
            {
                await RemoteAgentContracts.VerifyAsync();
                return 0;
            }
            if (args is ["--tasks-only"])
            {
                await WorkflowTaskContracts.VerifyAsync();
                return 0;
            }
            if (args is ["--invocation-only"])
            {
                var fixture = Directory.CreateTempSubdirectory("mingo-invocation-contract-").FullName;
                try { await InvocationContracts.VerifyAsync(fixture); }
                finally { Directory.Delete(fixture, recursive: true); }
                return 0;
            }
            if (args is ["--ledger-only"])
            {
                await ModelCallLedgerContracts.VerifyAsync();
                return 0;
            }
            if (args is ["--skills-only"])
            {
                await SkillContracts.VerifyAsync();
                return 0;
            }
            if (args is ["--profiles-only"])
            {
                await ProfileContracts.VerifyAsync();
                return 0;
            }
            if (args is ["--provider-expansion-only"])
            {
                await ProviderExpansionContracts.DashScopeAsync();
                await ProviderExpansionContracts.CatalogAsync();
                await ChatClientContracts.VerifyAsync();
                await ExtensionsAIBridgeContracts.VerifyAsync();
                return 0;
            }
            if (args is ["--workspace-only"])
            {
                await WorkspaceContracts.VerifyAsync();
                return 0;
            }
            await ContractSuites.RunAllAsync();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }
}

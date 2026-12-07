using MinGo.Agents.Providers;
using Microsoft.AspNetCore.DataProtection;

internal sealed class ProviderCredentials(IDataProtectionProvider protection, IWebHostEnvironment environment) : ICredentialResolver
{
    public ValueTask<string?> ResolveAsync(CredentialRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(request.CredentialSlot == "default"
            ? Get(request.ConnectionId, request.AccountScopeId) : null);
    }

    private readonly IDataProtector protector = protection.CreateProtector("MinGo.Agents.ProviderCredentials.v1");
    private readonly string directory = Path.Combine(environment.ContentRootPath, ServerConstants.DataDirectory, "credentials");
    private readonly object gate = new();

    private static string Hash(string value) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

    private string LegacyPath(string id, string scope) => Path.Combine(directory, Hash(id + "\n" + scope) + ".key");

    private string PathFor(string id, string scope) => Path.Combine(directory, Hash(id) + "-" + Hash(scope) + ".key");

    private string ExistingPath(string id, string scope)
    {
        var path = PathFor(id, scope);
        return File.Exists(path) ? path : LegacyPath(id, scope);
    }

    public void Migrate(ProviderSetting provider)
    {
        lock (gate)
        {
            var legacy = LegacyPath(provider.Id, provider.CredentialScope);
            if (File.Exists(legacy))
                File.Move(legacy, PathFor(provider.Id, provider.CredentialScope));
        }
    }

    public Dictionary<string, byte[]> RemoveAll(IEnumerable<ProviderSetting> providers)
    {
        lock (gate)
        {
            var backup = new Dictionary<string, byte[]>();
            if (!Directory.Exists(directory)) return backup;

            foreach (var provider in providers)
            {
                var paths = Directory.EnumerateFiles(directory, Hash(provider.Id) + "-*.key")
                    .Concat(new[] { provider.CredentialScope, "openai", "deepseek", "zen", "opencode-go" }
                        .Distinct(StringComparer.Ordinal).Select(scope => LegacyPath(provider.Id, scope)));
                foreach (var path in paths)
                    if (File.Exists(path)) backup.Add(path, File.ReadAllBytes(path));
            }

            try
            {
                foreach (var path in backup.Keys) File.Delete(path);
            }
            catch
            {
                Restore(backup);
                throw;
            }
            return backup;
        }
    }

    public void Restore(Dictionary<string, byte[]> backup)
    {
        lock (gate)
        {
            foreach (var (path, ciphertext) in backup)
                if (!File.Exists(path)) File.WriteAllBytes(path, ciphertext);
        }
    }

    public string? Get(string id, string scope)
    {
        lock (gate)
        {
            var path = ExistingPath(id, scope);
            return File.Exists(path) ? protector.Unprotect(File.ReadAllText(path)) : null;
        }
    }

    public bool Has(string id, string scope)
    {
        lock (gate) return File.Exists(ExistingPath(id, scope));
    }

    public void Set(string id, string scope, string? secret)
    {
        lock (gate)
        {
            var path = PathFor(id, scope);
            var legacy = LegacyPath(id, scope);
            if (secret is null)
            {
                if (Directory.Exists(directory))
                {
                    File.Delete(legacy);
                    File.Delete(path);
                }
                return;
            }
            Directory.CreateDirectory(directory);
            var temp = path + ServerConstants.TemporaryFileSuffix;
            try
            {
                File.WriteAllText(temp, protector.Protect(secret));
                File.Move(temp, path, overwrite: true);
                File.Delete(legacy);
            }
            finally { File.Delete(temp); }
        }
    }
}

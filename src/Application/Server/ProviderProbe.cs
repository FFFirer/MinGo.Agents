using MinGo.Agents.Core;
using MinGo.Agents.Providers;

internal sealed class RequestCredential(string? secret) : ICredentialResolver
{
    public ValueTask<string?> ResolveAsync(CredentialRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(secret);
    }
}

/// <summary>Provider connection probes and credential validation.</summary>
internal sealed class ProviderProbe(ProviderSettings settings)
{
    public Task<ModelSetting[]> ProbeAsync(ProviderSetting draft, string? secret, bool clear, CancellationToken ct)
    {
        var provider = draft with { Models = [] };
        settings.Build([provider]);
        return ProviderDirectory.DiscoverAuthenticatedAsync(settings.Suppliers.Get(provider.Kind), provider, settings.Http,
            ProbeCredential(provider, secret, clear), ct);
    }

    public async Task ProbeInferenceAsync(ProviderSetting draft, ModelSetting model, string? secret, bool clear, CancellationToken ct)
    {
        var resolved = settings.ResolveProtocols([draft with { Models = [model], EnableTools = false }]);
        var provider = resolved[0];
        settings.Build(resolved);
        var resolver = ProbeCredential(provider, secret, clear);
        var client = ProviderDirectory.CreateAuthenticated(settings.Suppliers.Get(provider.Kind), provider, settings.Http, resolver,
            maxOutputTokens: 32, protocols: settings.Protocols);
        var (_, bound) = client.BindRoute(model.Id, null, preferTools: false);
        AgentMessage response;
        try
        {
            response = await bound.CompleteAsync(new(Guid.NewGuid(), null, [new("user", "Reply with OK.")], []), null, ct);
        }
        catch (InvalidOperationException error) when (error is not ProviderAuthenticationException)
        {
            throw new HttpRequestException("The provider did not complete its response.", error);
        }
        if (string.IsNullOrEmpty(response.Text))
            throw new HttpRequestException("The provider returned no text.");
    }

    private ICredentialResolver ProbeCredential(ProviderSetting provider, string? secret, bool clear)
    {
        secret = ValidateCredential(provider, secret, clear);
        return secret is not null || clear ? new RequestCredential(secret) : settings.Credentials;
    }

    internal static string? ValidateCredential(ProviderSetting provider, string? secret, bool clear)
    {
        if (secret is null) return null;
        if (provider.Kind == ServerConstants.CompatibleProvider && provider.Authentication == "none")
            throw new ArgumentException("匿名连接无需 API 密钥。");
        if (clear || string.IsNullOrWhiteSpace(secret) || secret.Length > 4096 || secret.Any(char.IsControl))
            throw new ArgumentException("API 密钥格式无效。");
        if (provider.Kind == ServerConstants.CompatibleProvider)
        {
            var endpoint = new Uri(provider.Endpoint!);
            if (!endpoint.IsLoopback && endpoint.Scheme != "https")
                throw new ArgumentException("带密钥的远程兼容端点需要 HTTPS。");
        }
        return secret.Trim();
    }
}

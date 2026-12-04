using System.Net.Http.Headers;

namespace MinGo.Agents.Providers;

public sealed record CredentialRequest(string ConnectionId, string AccountScopeId, string CredentialSlot);

public interface ICredentialResolver
{
    ValueTask<string?> ResolveAsync(CredentialRequest request, CancellationToken cancellationToken);
}

public sealed class ProviderAuthenticationException(string message) : InvalidOperationException(message);

internal sealed class ConnectionAuthentication(ProviderSetting provider, ICredentialResolver credentials, string address, string mode)
{
    public async ValueTask ApplyAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var origin = new Uri(address);
        if (request.RequestUri is not { IsAbsoluteUri: true } target ||
            target.GetLeftPart(UriPartial.Authority) != origin.GetLeftPart(UriPartial.Authority) ||
            target.UserInfo.Length != 0)
            throw new ProviderAuthenticationException("The request endpoint is outside the provider connection.");


        if (mode == "none") return;
        if (mode is not ("auto" or "bearer" or "api-key"))
            throw new ProviderAuthenticationException("The provider authentication mode is invalid.");

        var credential = await credentials.ResolveAsync(
            new CredentialRequest(provider.Id, provider.CredentialScope, "default"), cancellationToken);
        if (string.IsNullOrWhiteSpace(credential))
        {
            if (mode != "auto")
                throw new ProviderAuthenticationException("Provider API key is not configured.");
            return;
        }

        if (target.Scheme != Uri.UriSchemeHttps && !(target.Scheme == Uri.UriSchemeHttp && target.IsLoopback))
            throw new ProviderAuthenticationException("Remote provider API keys require HTTPS.");
        if (credential.Any(char.IsControl))
            throw new ProviderAuthenticationException("Provider API key contains invalid characters.");
        if (mode == "api-key") request.Headers.Add("x-api-key", credential);
        else ApplyBearer(request, credential);
    }

    internal static void ApplyBearer(HttpRequestMessage request, string? credential)
    {
        if (!string.IsNullOrWhiteSpace(credential))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
    }
}

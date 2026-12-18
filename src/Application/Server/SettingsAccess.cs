using System.Net;

internal static class SettingsAccess
{
    internal static bool Allowed(HttpContext http)
    {
        var host = http.Request.Host.Host.Trim('[', ']');
        var origin = http.Request.Headers.Origin.ToString();
        var expectedOrigin = $"{http.Request.Scheme}://{http.Request.Host}";
        var peer = http.Connection.RemoteIpAddress;
        var loopback = peer is not null && IPAddress.IsLoopback(peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer);
        return loopback &&
            (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address)) &&
            http.Request.Headers["Sec-Fetch-Site"] != "cross-site" &&
            (origin.Length == 0 || string.Equals(origin, expectedOrigin, StringComparison.OrdinalIgnoreCase));
    }
}

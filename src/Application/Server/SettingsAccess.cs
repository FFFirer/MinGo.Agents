using System.Net;

internal static class SettingsAccess
{
    internal static bool Allowed(HttpContext http)
    {
        var host = http.Request.Host.Host;
        var origin = http.Request.Headers.Origin.ToString();
        var expectedOrigin = $"{http.Request.Scheme}://{http.Request.Host}";
        return http.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip) &&
            (host == "localhost" || IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address)) &&
            http.Request.Headers["Sec-Fetch-Site"] != "cross-site" &&
            (origin.Length == 0 || string.Equals(origin, expectedOrigin, StringComparison.OrdinalIgnoreCase));
    }
}

namespace Inferno.Server.Security;

/// <summary>
/// Support for <c>Inferno.Server --healthcheck</c>, which asks the running
/// server on the loopback HTTP listener whether it is ready.
/// </summary>
public static class HealthCheckProbe
{
    /// <summary>
    /// The <c>Host</c> header the probe has to send, or null when the default
    /// (<c>127.0.0.1</c>) is accepted. With <c>AllowedHosts</c> restricted to
    /// the public name, as recommended for production, ASP.NET Core's host
    /// filtering answers a request for <c>127.0.0.1</c> with 400, and the
    /// probe (and with it the Docker health check) reported a healthy server
    /// as not ready.
    /// </summary>
    public static string? ResolveHostHeader(string? allowedHosts)
    {
        var hosts = (allowedHosts ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (hosts.Length == 0 ||
            hosts.Any(host => host is "*" or "127.0.0.1"))
        {
            return null;
        }

        // "*.example.com" allows any subdomain, but not the bare pattern.
        var first = hosts[0];
        return first.StartsWith("*.", StringComparison.Ordinal)
            ? "health" + first[1..]
            : first;
    }
}

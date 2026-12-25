using System.Net;
using Microsoft.AspNetCore.Connections;

namespace Inferno.Server.Security;

/// <summary>
/// Limits the open connections of one client network (an IPv4 address or an
/// IPv6 /64, as for the rate limits). With only the global limit
/// (<c>Resources:MaxConcurrentConnections</c>), one host could hold every
/// place when Kestrel faces the internet directly, and nobody else could
/// connect. Checked before the TLS handshake. Trusted proxies are not
/// counted: behind one, every connection comes from it, and it limits its
/// own clients.
/// </summary>
public sealed class ConnectionsPerNetwork(int limit, TrustedProxies proxies, ILogger<ConnectionsPerNetwork> logger)
{
    private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(1);

    private readonly Dictionary<string, int> _open = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private long _lastWarning;

    public int Limit => limit;

    /// <summary>Kestrel connection middleware; added before <c>UseHttps</c>.</summary>
    public ConnectionDelegate Middleware(ConnectionDelegate next) => async connection =>
    {
        if (connection.RemoteEndPoint is not IPEndPoint remote || proxies.IsTrusted(remote.Address))
        {
            await next(connection);
            return;
        }

        var network = TrustedProxies.PartitionOf(remote.Address);
        if (!TryEnter(network))
        {
            WarnRefused(network);
            // Returning closes the connection.
            return;
        }

        try
        {
            await next(connection);
        }
        finally
        {
            Exit(network);
        }
    };

    internal bool TryEnter(string network)
    {
        lock (_gate)
        {
            _open.TryGetValue(network, out var open);
            if (open >= limit)
            {
                return false;
            }

            _open[network] = open + 1;
            return true;
        }
    }

    internal void Exit(string network)
    {
        lock (_gate)
        {
            if (_open.TryGetValue(network, out var open))
            {
                if (open <= 1)
                {
                    _open.Remove(network);
                }
                else
                {
                    _open[network] = open - 1;
                }
            }
        }
    }

    internal int OpenFrom(string network)
    {
        lock (_gate)
        {
            return _open.GetValueOrDefault(network);
        }
    }

    private void WarnRefused(string network)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastWarning);
        if (now - last < (long)WarningInterval.TotalMilliseconds && last != 0 ||
            Interlocked.CompareExchange(ref _lastWarning, now, last) != last)
        {
            return;
        }

        logger.LogWarning(
            "Refused a connection from {Network}: it already has {Limit} open (Inferno:Resources:MaxConnectionsPerNetwork).",
            network,
            limit);
    }
}

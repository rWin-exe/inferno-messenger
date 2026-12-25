using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Primitives;

namespace Inferno.Server.Security;

/// <summary>
/// Decides whose word on the client address counts. A request that reaches
/// Inferno through a reverse proxy carries the proxy's address on the socket;
/// the real client is named in <c>X-Real-IP</c> or <c>X-Forwarded-For</c>.
/// Those headers are only believed when the socket peer is loopback or one of
/// the configured proxies (<c>Inferno:RateLimits:TrustedProxies</c>), so a
/// client that talks to Inferno directly cannot pick its own rate-limit
/// partition.
/// </summary>
public sealed class TrustedProxies
{
    private readonly IPNetwork[] _networks;

    public TrustedProxies(IEnumerable<string>? entries)
    {
        List<IPNetwork> networks = [];
        foreach (var entry in entries ?? [])
        {
            if (TryParseEntry(entry, out var network))
            {
                networks.Add(network);
            }
            else if (!string.IsNullOrWhiteSpace(entry))
            {
                throw new InvalidOperationException(
                    $"Invalid trusted proxy '{entry}' in Inferno:RateLimits:TrustedProxies. Use an IP address or a CIDR network such as 172.18.0.0/16.");
            }
        }

        _networks = [.. networks];
    }

    /// <summary>Only loopback peers are trusted (the default).</summary>
    public static TrustedProxies LoopbackOnly { get; } = new([]);

    public int Count => _networks.Length;

    public bool IsTrusted(IPAddress address)
    {
        address = Normalize(address);
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        foreach (var network in _networks)
        {
            if (network.Contains(address))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The address that identifies the caller: the socket peer, or – behind a
    /// trusted proxy – the client the proxy names.
    /// </summary>
    public IPAddress? ResolveClientAddress(HttpContext context)
    {
        var remote = context.Connection.RemoteIpAddress is { } peer ? Normalize(peer) : null;
        if (remote is null || !IsTrusted(remote))
        {
            return remote;
        }

        // Every proxy appends the address it received the request from, so the
        // entries are only trustworthy from the right: walk back over trusted
        // proxies and stop at the first address that is not one of them.
        // Everything further left was supplied by the client and may be forged.
        if (RightmostUntrusted(context.Request.Headers["X-Forwarded-For"]) is { } forwarded)
        {
            return forwarded;
        }

        // X-Real-IP only counts when the proxy sent no X-Forwarded-For at
        // all (deploy/Caddyfile sets both). A proxy that merely appends to
        // X-Forwarded-For passes a client's own X-Real-IP through; taken
        // first, it let every request choose its rate-limit partition, and
        // name a network the account's sign-in throttle exempts.
        if (TryParseAddress(context.Request.Headers["X-Real-IP"].FirstOrDefault(), out var realIp))
        {
            return realIp;
        }

        return remote;
    }

    /// <summary>
    /// The rate-limit partition of the caller: its address, or for IPv6 its
    /// /64 network (see <see cref="PartitionOf"/>).
    /// </summary>
    public string ClientKey(HttpContext context) =>
        ResolveClientAddress(context) is { } address ? PartitionOf(address) : "unknown";

    /// <summary>
    /// IPv4 clients are partitioned per address. An IPv6 client normally holds
    /// a whole /64 (privacy extensions hand out new addresses all the time),
    /// so a per-address partition gave anyone with one connection 2^64 fresh
    /// rate-limit budgets; IPv6 is therefore partitioned by its /64 network.
    /// </summary>
    public static string PartitionOf(IPAddress address)
    {
        address = Normalize(address);
        if (address.AddressFamily != AddressFamily.InterNetworkV6 || IPAddress.IsLoopback(address))
        {
            return address.ToString();
        }

        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out _);
        bytes[8..].Clear();
        return $"{new IPAddress(bytes)}/64";
    }

    private IPAddress? RightmostUntrusted(StringValues headerValues)
    {
        // Several headers may be present; together they form one list.
        IPAddress? candidate = null;
        for (var headerIndex = headerValues.Count - 1; headerIndex >= 0; headerIndex--)
        {
            var parts = (headerValues[headerIndex] ?? string.Empty).Split(
                ',',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (var index = parts.Length - 1; index >= 0; index--)
            {
                if (!TryParseAddress(parts[index], out var address))
                {
                    // A malformed hop: nothing to its left can be trusted.
                    return candidate;
                }

                candidate = address;
                if (!IsTrusted(address))
                {
                    return address;
                }
            }
        }

        // Every hop was a trusted proxy; the leftmost one is the best we know.
        return candidate;
    }

    private static bool TryParseAddress(string? value, out IPAddress address)
    {
        address = IPAddress.None;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        // "[2001:db8::1]:443" and "203.0.113.9:443" carry a port.
        if (trimmed.StartsWith('[') && trimmed.IndexOf(']') is > 0 and var close)
        {
            trimmed = trimmed[1..close];
        }
        else if (trimmed.Count(character => character == ':') == 1)
        {
            trimmed = trimmed[..trimmed.IndexOf(':')];
        }

        if (!IPAddress.TryParse(trimmed, out var parsed))
        {
            return false;
        }

        address = Normalize(parsed);
        return true;
    }

    private static bool TryParseEntry(string? entry, out IPNetwork network)
    {
        network = default;
        if (string.IsNullOrWhiteSpace(entry))
        {
            return false;
        }

        var trimmed = entry.Trim();
        if (trimmed.Contains('/'))
        {
            return IPNetwork.TryParse(trimmed, out network);
        }

        if (!IPAddress.TryParse(trimmed, out var address))
        {
            return false;
        }

        address = Normalize(address);
        network = new IPNetwork(address, address.GetAddressBytes().Length * 8);
        return true;
    }

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}

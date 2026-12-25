using System.Net;
using Microsoft.AspNetCore.Http;
using Inferno.Server.Security;
using Xunit;

namespace Inferno.Tests;

public sealed class RateLimitClientKeyTests
{
    [Fact]
    public void Uses_the_forwarded_client_ip_for_a_loopback_proxy()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers["X-Real-IP"] = "198.51.100.7";

        Assert.Equal("198.51.100.7", RateLimiting.ClientKey(context));
    }

    [Fact]
    public void Falls_back_to_x_forwarded_for_and_ignores_the_proxy_hop()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.IPv6Loopback;
        context.Request.Headers["X-Forwarded-For"] = "203.0.113.9, 127.0.0.1";

        Assert.Equal("203.0.113.9", RateLimiting.ClientKey(context));
    }

    [Fact]
    public void Does_not_trust_forwarded_headers_from_a_remote_client()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
        context.Request.Headers["X-Real-IP"] = "198.51.100.7";

        Assert.Equal("192.0.2.10", RateLimiting.ClientKey(context));
    }

    [Fact]
    public void Ignores_an_invalid_forwarded_header()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers["X-Real-IP"] = "not-an-ip";

        Assert.Equal("127.0.0.1", RateLimiting.ClientKey(context));
    }

    [Fact]
    public void A_client_cannot_pick_its_partition_by_prepending_to_x_forwarded_for()
    {
        // nginx' $proxy_add_x_forwarded_for appends the real peer to whatever
        // the client sent. The leftmost entry is the client's own claim.
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers["X-Forwarded-For"] = "1.2.3.4, 198.51.100.7";

        Assert.Equal("198.51.100.7", RateLimiting.ClientKey(context));
    }

    [Fact]
    public void Several_forwarded_headers_form_one_list()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers.Append("X-Forwarded-For", "1.2.3.4");
        context.Request.Headers.Append("X-Forwarded-For", "198.51.100.7, 127.0.0.1");

        Assert.Equal("198.51.100.7", RateLimiting.ClientKey(context));
    }

    [Fact]
    public void A_configured_proxy_network_is_trusted_and_skipped()
    {
        var proxies = new TrustedProxies(["172.18.0.0/16"]);
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("172.18.0.5");
        context.Request.Headers["X-Forwarded-For"] = "203.0.113.9, 172.18.0.4";

        Assert.Equal("203.0.113.9", RateLimiting.ClientKey(context, proxies));
    }

    [Fact]
    public void A_peer_outside_the_configured_proxies_is_not_trusted()
    {
        var proxies = new TrustedProxies(["172.18.0.0/16"]);
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("172.19.0.5");
        context.Request.Headers["X-Real-IP"] = "203.0.113.9";

        Assert.Equal("172.19.0.5", RateLimiting.ClientKey(context, proxies));
    }

    [Fact]
    public void Forwarded_addresses_with_ports_and_mapped_ipv4_are_normalized()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:127.0.0.1");
        context.Request.Headers["X-Forwarded-For"] = "[2001:db8::1]:443";

        Assert.Equal("2001:db8::/64", RateLimiting.ClientKey(context));
    }

    [Fact]
    public void Ipv6_clients_share_the_partition_of_their_64_network()
    {
        // Rotating through the /64 (privacy extensions, or on purpose) must
        // not reset the budget; another /64 is another client.
        Assert.Equal(
            TrustedProxies.PartitionOf(IPAddress.Parse("2001:db8:1:2:aaaa::1")),
            TrustedProxies.PartitionOf(IPAddress.Parse("2001:db8:1:2:ffff:ffff:ffff:fffe")));
        Assert.NotEqual(
            TrustedProxies.PartitionOf(IPAddress.Parse("2001:db8:1:2::1")),
            TrustedProxies.PartitionOf(IPAddress.Parse("2001:db8:1:3::1")));
        Assert.Equal("::1", TrustedProxies.PartitionOf(IPAddress.IPv6Loopback));
        Assert.Equal("192.0.2.10", TrustedProxies.PartitionOf(IPAddress.Parse("::ffff:192.0.2.10")));
    }

    [Fact]
    public void An_invalid_trusted_proxy_entry_fails_loudly()
    {
        Assert.Throws<InvalidOperationException>(() => new TrustedProxies(["not-a-network"]));
    }

    [Fact]
    public void A_client_cannot_pick_its_partition_with_its_own_x_real_ip()
    {
        // A proxy that only appends to X-Forwarded-For passes the client's
        // own X-Real-IP through. Believed first, it gave every request a
        // partition of its choice.
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers["X-Real-IP"] = "1.2.3.4";
        context.Request.Headers["X-Forwarded-For"] = "198.51.100.7";

        Assert.Equal("198.51.100.7", RateLimiting.ClientKey(context));
    }
}

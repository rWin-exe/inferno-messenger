using System.Net;
using Inferno.Server.Security;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Inferno.Tests;

public sealed class ConnectionsPerNetworkTests
{
    [Fact]
    public async Task One_network_cannot_hold_more_than_its_share()
    {
        var limiter = new ConnectionsPerNetwork(2, TrustedProxies.LoopbackOnly, NullLogger<ConnectionsPerNetwork>.Instance);
        var release = new TaskCompletionSource();
        var served = 0;
        var pipeline = limiter.Middleware(async _ =>
        {
            Interlocked.Increment(ref served);
            await release.Task;
        });

        var first = pipeline(Connection("203.0.113.7"));
        var second = pipeline(Connection("203.0.113.7"));
        await pipeline(Connection("203.0.113.7"));

        // Another network, an IPv6 /64 and loopback are not affected.
        var other = pipeline(Connection("198.51.100.1"));
        var v6 = pipeline(Connection("2001:db8:1:2::1"));
        var local = pipeline(Connection("127.0.0.1"));
        Assert.Equal(5, served);

        // A second address in the same /64 counts against it.
        var v6Second = pipeline(Connection("2001:db8:1:2::ffff"));
        await pipeline(Connection("2001:db8:1:2:ffff::1"));
        Assert.Equal(6, served);

        release.SetResult();
        await Task.WhenAll(first, second, other, v6, local, v6Second);
        Assert.Equal(0, limiter.OpenFrom("203.0.113.7"));
        Assert.Equal(0, limiter.OpenFrom("2001:db8:1:2::/64"));

        // Places are given back when connections close.
        await pipeline(Connection("203.0.113.7"));
        Assert.Equal(7, served);
    }

    private static ConnectionContext Connection(string address) =>
        new FakeConnection(new IPEndPoint(IPAddress.Parse(address), 50_000));

    private sealed class FakeConnection(EndPoint remote) : ConnectionContext
    {
        public override string ConnectionId { get; set; } = Guid.NewGuid().ToString("N");
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override IDictionary<object, object?> Items { get; set; } = new Dictionary<object, object?>();
        public override System.IO.Pipelines.IDuplexPipe Transport { get; set; } = null!;
        public override EndPoint? RemoteEndPoint { get; set; } = remote;
    }
}

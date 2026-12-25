using Inferno.Server.Services;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Tests;

public sealed class DevicePairingRelayTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_message_is_handed_to_its_target_once_and_in_order()
    {
        var relay = new DevicePairingRelay(new TestClock(Start));
        var user = Guid.NewGuid();
        var from = Guid.NewGuid();
        var target = Guid.NewGuid();
        var other = Guid.NewGuid();
        relay.Put(user, new DevicePairingMessageRequest(from, target, "one"));
        relay.Put(user, new DevicePairingMessageRequest(from, other, "for the other"));
        relay.Put(user, new DevicePairingMessageRequest(from, target, "two"));

        Assert.Empty(relay.Take(Guid.NewGuid(), target));
        Assert.Equal(["one", "two"], relay.Take(user, target).Select(message => message.Payload));
        Assert.Empty(relay.Take(user, target));
        Assert.Equal("for the other", Assert.Single(relay.Take(user, other)).Payload);
    }

    [Fact]
    public void A_message_nobody_fetched_runs_out()
    {
        var clock = new TestClock(Start);
        var relay = new DevicePairingRelay(clock);
        var user = Guid.NewGuid();
        var target = Guid.NewGuid();
        relay.Put(user, new DevicePairingMessageRequest(Guid.NewGuid(), target, "old"));
        clock.Advance(DevicePairingRelay.Lifetime + TimeSpan.FromSeconds(1));
        relay.Put(user, new DevicePairingMessageRequest(Guid.NewGuid(), target, "new"));

        Assert.Equal("new", Assert.Single(relay.Take(user, target)).Payload);
    }

    [Fact]
    public void An_account_keeps_only_the_newest_messages()
    {
        var relay = new DevicePairingRelay(new TestClock(Start));
        var user = Guid.NewGuid();
        var target = Guid.NewGuid();
        for (var index = 0; index < DevicePairingRelay.MaxPerAccount + 5; index++)
        {
            relay.Put(user, new DevicePairingMessageRequest(Guid.NewGuid(), target, index.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        var taken = relay.Take(user, target);
        Assert.Equal(DevicePairingRelay.MaxPerAccount, taken.Count);
        Assert.Equal("5", taken[0].Payload);
    }
}

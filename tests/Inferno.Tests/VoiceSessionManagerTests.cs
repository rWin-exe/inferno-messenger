using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Services;
using Xunit;

namespace Inferno.Tests;

public sealed class VoiceSessionManagerTests
{
    [Fact]
    public void CreateAndRemove_Session()
    {
        var manager = new VoiceSessionManager(NullLogger<VoiceSessionManager>.Instance);
        var userId = Guid.NewGuid();
        var channelId = Guid.NewGuid();

        var session = manager.Create(userId, channelId, "connection-1", 4);
        Assert.Same(session, manager.GetByNumber(session.Number));
        Assert.Same(session, manager.GetByUser(userId));
        Assert.Equal(1, manager.CountInChannel(channelId));

        manager.RemoveByUser(userId);
        Assert.Null(manager.GetByUser(userId));
        Assert.Null(manager.GetByNumber(session.Number));
    }

    [Fact]
    public void TracksChannelSessions()
    {
        var manager = new VoiceSessionManager(NullLogger<VoiceSessionManager>.Instance);
        var userId = Guid.NewGuid();
        var channelId = Guid.NewGuid();

        var session = manager.Create(userId, channelId, "connection", 4);
        Assert.Same(session, Assert.Single(manager.GetChannelSessions(channelId)));
    }

    [Fact]
    public void EnforcesChannelCapacity()
    {
        var manager = new VoiceSessionManager(NullLogger<VoiceSessionManager>.Instance);
        var channelId = Guid.NewGuid();

        manager.Create(Guid.NewGuid(), channelId, "a", 2);
        manager.Create(Guid.NewGuid(), channelId, "b", 2);
        Assert.Throws<VoiceException>(() =>
            manager.Create(Guid.NewGuid(), channelId, "c", 2));
    }

    [Fact]
    public void Rejoining_A_Full_Channel_Replaces_The_Own_Session()
    {
        var manager = new VoiceSessionManager(NullLogger<VoiceSessionManager>.Instance);
        var channelId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var stale = manager.Create(userId, channelId, "old-connection", 2);
        manager.Create(Guid.NewGuid(), channelId, "other", 2);

        // Reconnect on a new SignalR connection before the old one timed out.
        var fresh = manager.Create(userId, channelId, "new-connection", 2);

        Assert.Null(manager.GetByNumber(stale.Number));
        Assert.Same(fresh, manager.GetByUser(userId));
        Assert.Throws<VoiceException>(() =>
            manager.Create(Guid.NewGuid(), channelId, "third", 2));
    }

    [Fact]
    public void ReplacingUserSession_RemovesOldNumber()
    {
        var manager = new VoiceSessionManager(NullLogger<VoiceSessionManager>.Instance);
        var userId = Guid.NewGuid();
        var first = manager.Create(userId, Guid.NewGuid(), "one", 4);
        var second = manager.Create(userId, Guid.NewGuid(), "two", 4);

        Assert.Null(manager.GetByNumber(first.Number));
        Assert.Same(second, manager.GetByUser(userId));
        Assert.Equal(1, manager.Count);
    }

    [Fact]
    public void Session_numbers_are_unique_and_room_numbers_the_smallest_free_ones()
    {
        var manager = new VoiceSessionManager(NullLogger<VoiceSessionManager>.Instance);
        var channelId = Guid.NewGuid();
        var first = manager.Create(Guid.NewGuid(), channelId, "a", 8);
        var second = manager.Create(Guid.NewGuid(), channelId, "b", 8);
        var third = manager.Create(Guid.NewGuid(), channelId, "c", 8);
        var elsewhere = manager.Create(Guid.NewGuid(), Guid.NewGuid(), "d", 8);

        // The number in every datagram of a client: never 0, one per session.
        VoiceSession[] all = [first, second, third, elsewhere];
        Assert.DoesNotContain(all, session => session.Number == 0);
        Assert.Equal(all.Length, all.Select(session => session.Number).Distinct().Count());
        Assert.All(all, session => Assert.Same(session, manager.GetByNumber(session.Number)));

        // The number the relay names a speaker by: per room, from 1.
        Assert.Equal(1, first.Index);
        Assert.Equal(2, second.Index);
        Assert.Equal(3, third.Index);
        Assert.Equal(1, elsewhere.Index);

        // Whoever comes next takes the smallest number free, also on a rejoin.
        manager.Remove(second);
        Assert.Equal(2, manager.Create(Guid.NewGuid(), channelId, "e", 8).Index);
        Assert.Equal(1, manager.Create(first.UserId, channelId, "a2", 8).Index);
        Assert.Equal([1, 2, 3], manager.GetRoster(channelId).Select(session => (int)session.Index).Order());
    }

    [Fact]
    public void The_roster_of_a_channel_is_replaced_never_changed()
    {
        var manager = new VoiceSessionManager(NullLogger<VoiceSessionManager>.Instance);
        var channelId = Guid.NewGuid();
        var otherChannelId = Guid.NewGuid();
        Assert.Empty(manager.GetRoster(channelId));

        var first = manager.Create(Guid.NewGuid(), channelId, "a", 8);
        var alone = manager.GetRoster(channelId);
        var second = manager.Create(Guid.NewGuid(), channelId, "b", 8);
        var both = manager.GetRoster(channelId);

        // The relay iterates a roster while members join and leave: an
        // array it already holds must not change under it.
        Assert.Equal([first], alone);
        Assert.Equal([first, second], both);
        Assert.Same(both, manager.GetRoster(channelId));

        // Moving to another channel leaves the first roster without the user.
        var moved = manager.Create(first.UserId, otherChannelId, "a2", 8);
        Assert.Equal([second], manager.GetRoster(channelId));
        Assert.Equal([moved], manager.GetRoster(otherChannelId));
        Assert.Equal([first, second], both);

        manager.Remove(second);
        Assert.Empty(manager.GetRoster(channelId));
        Assert.Equal(0, manager.CountInChannel(channelId));
        Assert.Single(manager.RemoveByChannel(otherChannelId));
        Assert.Equal(0, manager.Count);
    }

    [Fact]
    public void Silence_is_measured_on_a_monotonic_clock()
    {
        var clock = new SteppingClock();
        var manager = new VoiceSessionManager(Microsoft.Extensions.Logging.Abstractions.NullLogger<VoiceSessionManager>.Instance, clock);
        var session = manager.Create(Guid.NewGuid(), Guid.NewGuid(), "connection", 8);

        // The wall clock jumps a day ahead (NTP, resume): the session has
        // not been silent for that long and stays.
        clock.WallClock += TimeSpan.FromDays(1);
        Assert.Empty(manager.RemoveStale(TimeSpan.FromSeconds(90)));

        clock.Elapsed += TimeSpan.FromSeconds(91);
        Assert.Same(session, Assert.Single(manager.RemoveStale(TimeSpan.FromSeconds(90))));
    }

    private sealed class SteppingClock : TimeProvider
    {
        public DateTimeOffset WallClock { get; set; } = DateTimeOffset.Parse("2026-11-20T10:00:00Z");
        public TimeSpan Elapsed { get; set; }

        public override DateTimeOffset GetUtcNow() => WallClock;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Elapsed.Ticks;
    }
}

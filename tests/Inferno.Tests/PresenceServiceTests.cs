using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared;
using Xunit;

namespace Inferno.Tests;

public sealed class PresenceServiceTests
{
    [Fact]
    public void Renaming_Without_A_Status_Change_Is_Published()
    {
        var presence = new PresenceService();
        var user = CreateUser("Alpha", "afk");
        presence.Connect(user, "connection-1");

        // The status stays the same; only the display name changes.
        var state = presence.UpdateProfile(user.Id, "Alpha Prime", "afk");

        Assert.NotNull(state);
        Assert.Equal("Alpha Prime", state.DisplayName);
        Assert.Equal("afk", state.Status);
    }

    [Fact]
    public void A_Status_Change_Is_Published()
    {
        var presence = new PresenceService();
        var user = CreateUser("Alpha", string.Empty);
        presence.Connect(user, "connection-1");

        var state = presence.UpdateProfile(user.Id, "Alpha", "in game");

        Assert.NotNull(state);
        Assert.Equal("in game", state.Status);
    }

    [Fact]
    public void An_Unchanged_Profile_Is_Not_Published_Again()
    {
        var presence = new PresenceService();
        var user = CreateUser("Alpha", "afk");
        presence.Connect(user, "connection-1");

        Assert.Null(presence.UpdateProfile(user.Id, "Alpha", "afk"));
    }

    [Fact]
    public void An_Offline_User_Has_No_Presence_To_Publish()
    {
        var presence = new PresenceService();

        Assert.Null(presence.UpdateProfile(Guid.NewGuid(), "Ghost", string.Empty));
    }

    private static User CreateUser(string displayName, string status) => new()
    {
        Id = Guid.NewGuid(),
        Username = displayName.ToLowerInvariant(),
        DisplayName = displayName,
        PasswordHash = "not-used",
        Role = InfernoRoles.Member,
        Accent = "#F2A65A",
        Status = status,
        CreatedAt = DateTimeOffset.UtcNow,
        LastSeenAt = DateTimeOffset.UtcNow
    };

    [Fact]
    public void A_mute_is_known_without_asking_the_database()
    {
        var presence = new PresenceService();
        var now = DateTimeOffset.Parse("2026-11-23T10:00:00Z");
        var user = CreateUser("Alpha", string.Empty);
        user.MutedUntil = now.AddMinutes(10);
        presence.Connect(user, "connection-1");

        Assert.True(presence.IsMuted(user.Id, now));
        Assert.False(presence.IsMuted(user.Id, now.AddMinutes(11)));

        presence.SetMutedUntil(user.Id, null);
        Assert.False(presence.IsMuted(user.Id, now));

        presence.SetMutedUntil(user.Id, now.AddMinutes(30));
        Assert.True(presence.IsMuted(user.Id, now.AddMinutes(20)));

        // Someone who is not online is not typing either.
        Assert.False(presence.IsMuted(Guid.NewGuid(), now));
    }

    [Fact]
    public void A_broken_connection_keeps_the_member_listed_until_the_grace_period_is_over()
    {
        var clock = new VoiceRelayEngineTests.ManualClock();
        var presence = new PresenceService(clock: clock, offlineGrace: TimeSpan.FromSeconds(12));
        var user = CreateUser("Alpha", string.Empty);
        presence.Connect(user, "connection-1");

        // The connection broke; the client is probably reconnecting.
        var broken = presence.Disconnect("connection-1", closed: false);
        Assert.False(broken.WentOffline);
        Assert.True(presence.IsOnline(user.Id));
        Assert.Empty(presence.CollectExpired());

        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.Empty(presence.CollectExpired());

        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal([user.Id], presence.CollectExpired());
        Assert.False(presence.IsOnline(user.Id));
        Assert.Empty(presence.CollectExpired());
    }

    [Fact]
    public void A_member_who_reconnects_in_time_never_went_offline_for_anyone()
    {
        var clock = new VoiceRelayEngineTests.ManualClock();
        var presence = new PresenceService(clock: clock, offlineGrace: TimeSpan.FromSeconds(12));
        var user = CreateUser("Alpha", "afk");
        Assert.True(presence.Connect(user, "connection-1").BecameOnline);
        var since = presence.Get(user.Id)!.OnlineSince;
        presence.Disconnect("connection-1", closed: false);

        clock.Advance(TimeSpan.FromSeconds(3));
        var back = presence.Connect(user, "connection-2");

        // No offline was announced, so no arrival is announced either.
        Assert.False(back.BecameOnline);
        Assert.Equal(since, back.User!.OnlineSince);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(presence.CollectExpired());
        Assert.True(presence.IsOnline(user.Id));
    }

    [Fact]
    public void A_member_who_comes_back_changed_is_announced()
    {
        var clock = new VoiceRelayEngineTests.ManualClock();
        var presence = new PresenceService(clock: clock, offlineGrace: TimeSpan.FromSeconds(12));
        var user = CreateUser("Alpha", "afk");
        presence.Connect(user, "connection-1");
        presence.Disconnect("connection-1", closed: false);

        user.Status = "back";
        var back = presence.Connect(user, "connection-2");

        Assert.True(back.BecameOnline);
        Assert.Equal("back", back.User!.Status);
    }

    [Fact]
    public void A_closed_connection_and_a_server_without_grace_period_take_the_member_offline_at_once()
    {
        var clock = new VoiceRelayEngineTests.ManualClock();
        var graceful = new PresenceService(clock: clock, offlineGrace: TimeSpan.FromSeconds(12));
        var user = CreateUser("Alpha", string.Empty);
        graceful.Connect(user, "connection-1");

        // Signed out or quit: nothing to wait for.
        Assert.True(graceful.Disconnect("connection-1", closed: true).WentOffline);
        Assert.False(graceful.IsOnline(user.Id));

        var immediate = new PresenceService(clock: clock);
        immediate.Connect(user, "connection-1");
        Assert.True(immediate.Disconnect("connection-1", closed: false).WentOffline);
    }

    [Fact]
    public void A_second_device_keeps_the_member_online_without_any_grace_period()
    {
        var clock = new VoiceRelayEngineTests.ManualClock();
        var presence = new PresenceService(clock: clock, offlineGrace: TimeSpan.FromSeconds(12));
        var user = CreateUser("Alpha", string.Empty);
        presence.Connect(user, "desktop");
        presence.Connect(user, "phone");

        Assert.False(presence.Disconnect("phone", closed: false).WentOffline);
        clock.Advance(TimeSpan.FromMinutes(1));

        Assert.Empty(presence.CollectExpired());
        Assert.True(presence.IsOnline(user.Id));
    }

    [Fact]
    public void A_broken_connection_ends_the_members_voice_presence_at_once()
    {
        var clock = new VoiceRelayEngineTests.ManualClock();
        var presence = new PresenceService(clock: clock, offlineGrace: TimeSpan.FromSeconds(12));
        var user = CreateUser("Alpha", string.Empty);
        presence.Connect(user, "connection-1");
        Assert.True(presence.SetVoice(user.Id, "connection-1", Guid.NewGuid(), false, false));

        var broken = presence.Disconnect("connection-1", closed: false);

        // Still listed, but no longer shown in the room's voice: the voice
        // session ended with the connection.
        Assert.True(broken.LostVoice);
        Assert.NotNull(broken.User);
        Assert.Null(broken.User.VoiceChannelId);
    }
}

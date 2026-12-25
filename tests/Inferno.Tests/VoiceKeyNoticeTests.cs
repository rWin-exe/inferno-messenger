using Inferno.Client.Models;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// Every call is encrypted; a member without the key hears nothing and
/// cannot be heard. The room sees who, once the gap has lasted longer than
/// a key exchange takes: the clock starts when the member is first seen
/// without a key and is not reset by unrelated presence updates.
/// </summary>
public sealed class VoiceKeyNoticeTests
{
    private static readonly Guid Room = Guid.NewGuid();
    private static readonly Guid OtherRoom = Guid.NewGuid();

    [Fact]
    public void The_Time_Without_A_Key_Counts_From_The_First_Report()
    {
        var member = new MemberViewModel(Guid.NewGuid());
        member.Apply(Presence(Room, keyMissing: true), new Dictionary<Guid, string>());
        var since = member.VoiceKeyMissingSince;
        Assert.True(member.VoiceKeyMissing);
        Assert.NotNull(since);

        // Muting does not restart the clock.
        member.Apply(Presence(Room, keyMissing: true, muted: true), new Dictionary<Guid, string>());
        Assert.Equal(since, member.VoiceKeyMissingSince);

        // The key arrived.
        member.Apply(Presence(Room, keyMissing: false), new Dictionary<Guid, string>());
        Assert.False(member.VoiceKeyMissing);
        Assert.Null(member.VoiceKeyMissingSince);
    }

    [Fact]
    public void Another_Call_Or_Leaving_Starts_Over()
    {
        var member = new MemberViewModel(Guid.NewGuid());
        member.Apply(Presence(Room, keyMissing: true), new Dictionary<Guid, string>());
        var first = member.VoiceKeyMissingSince;

        member.Apply(Presence(OtherRoom, keyMissing: true), new Dictionary<Guid, string>());
        Assert.True(member.VoiceKeyMissing);
        Assert.NotNull(member.VoiceKeyMissingSince);
        Assert.True(member.VoiceKeyMissingSince >= first);

        // Out of voice there is no key to miss.
        member.Apply(Presence(null, keyMissing: true), new Dictionary<Guid, string>());
        Assert.False(member.VoiceKeyMissing);
        Assert.Null(member.VoiceKeyMissingSince);
    }

    [Fact]
    public void A_Member_Seen_In_Voice_Before_The_Rooms_Learns_The_Room_Name_Later()
    {
        var member = new MemberViewModel(Guid.NewGuid());
        member.Apply(Presence(Room, keyMissing: false), new Dictionary<Guid, string>());
        Assert.True(member.IsInVoice);
        Assert.DoesNotContain("Lobby", member.StatusLine, StringComparison.Ordinal);

        member.UpdateVoiceRoom(new Dictionary<Guid, string> { [Room] = "Lobby", [OtherRoom] = "Gaming" });

        Assert.EndsWith("Lobby", member.StatusLine, StringComparison.Ordinal);
    }

    private static PresenceUserDto Presence(Guid? channel, bool keyMissing, bool muted = false) => new(
        Guid.NewGuid(),
        "anna",
        "Anna",
        "member",
        "#F2A65A",
        string.Empty,
        channel,
        muted,
        false,
        keyMissing,
        DateTimeOffset.UtcNow);
}

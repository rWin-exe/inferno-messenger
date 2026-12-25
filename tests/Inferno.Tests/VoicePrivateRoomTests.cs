using Inferno.Client.Localization;
using Inferno.Client.Services;
using Inferno.Shared.Crypto;
using Xunit;
using static Inferno.Tests.VoiceE2eeManagerTests;

namespace Inferno.Tests;

/// <summary>
/// The call of a private room: only the members its owner's signed list
/// gives get the key, and a key is taken only from them. Whom the server lets
/// into the call besides hears and sees nothing; while the list is not known
/// or does not hold, nobody gets a key. A public room's call is unchanged.
/// </summary>
public sealed class VoicePrivateRoomTests
{
    private const string HaltedText = "Angehalten: {0} Bis das geklärt ist, hörst du nichts, und niemand hört dich.";

    [Fact]
    public async Task Only_members_get_the_key_and_one_the_server_let_in_gets_nothing()
    {
        // The lowest user id leads: Mallory, whom the server let in, would
        // have handed out the key and received it from nobody.
        var channelId = Guid.NewGuid();
        var (mallory, alice, bob) = (Device(1), Device(2), Device(3));
        var hub = new FakeVoiceHub(channelId, mallory, alice, bob);
        MembersAre([alice, bob], mallory, alice, bob);
        var malloryManager = new VoiceE2eeManager(mallory, hub.GetTransport(mallory.UserId));
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));

        await malloryManager.StartAsync(channelId, privateRoom: true);
        await aliceManager.StartAsync(channelId, privateRoom: true);
        await bobManager.StartAsync(channelId, privateRoom: true);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);

        // Alice, the lowest member, leads.
        var frame = aliceManager.EncryptFrame([1, 2, 3], 1);
        Assert.NotNull(frame);
        Assert.True(bobManager.TryDecryptFrame(alice.UserId, 1, frame, out var opus));
        Assert.Equal([1, 2, 3], opus);
        Assert.False(malloryManager.TryDecryptFrame(alice.UserId, 1, frame, out _));
        Assert.Empty(hub.DeliveredTo(mallory.UserId));

        // Asking does not help her.
        await hub.GetTransport(mallory.UserId).RequestVoiceKeyAsync(channelId, VoiceE2eeCrypto.NewRequestNonce());
        await Task.Delay(200);
        Assert.Empty(hub.DeliveredTo(mallory.UserId));

        // The screen share is sealed with the same key.
        var image = aliceManager.SealScreenFrame([0xFF, 0xD8, 7, 0xFF, 0xD9]);
        Assert.NotNull(image);
        Assert.Equal(ScreenFrameOpen.NoKey, malloryManager.TryOpenScreenFrame(alice.UserId, image, out _));
        Assert.Equal(ScreenFrameOpen.Opened, bobManager.TryOpenScreenFrame(alice.UserId, image, out _));

        // Not even a member makes her heard by speaking in her name.
        var key = alice.HandedOut[aliceManager.CurrentEpoch];
        using var cipher = VoiceE2eeCrypto.CreateFrameCipher(key, channelId, aliceManager.CurrentEpoch, mallory.UserId);
        var inHerName = VoiceE2eeCrypto.EncryptFrame(cipher, channelId, aliceManager.CurrentEpoch, mallory.UserId, 2, [6, 6]);
        Assert.False(bobManager.TryDecryptFrame(mallory.UserId, 2, inHerName, out _));

        // Everyone sees who she is, and she sees why she hears nothing. She
        // has no fingerprint in the call to compare either.
        Assert.True(aliceManager.IsNotAdmitted(channelId, mallory.UserId));
        Assert.False(aliceManager.IsNotAdmitted(channelId, bob.UserId));
        Assert.Equal(2, aliceManager.SafetyNumber!.Split('\n').Length);
        Assert.False(malloryManager.IsReady);
        Assert.True(malloryManager.HasProblem);
        Assert.Equal(
            AppLocalization.Translate("Du bist nicht mit dem Raumcode beigetreten, und der Besitzer hat dich nicht aufgenommen: Niemand gibt dir den Schlüssel des Gesprächs, du hörst nichts, und niemand hört dich. Tritt mit dem Raumcode bei, oder bitte den Besitzer, dich aufzunehmen."),
            malloryManager.StatusText);

        await malloryManager.StopAsync();
        await aliceManager.StopAsync();
        await bobManager.StopAsync();
    }

    [Fact]
    public async Task A_key_from_one_the_list_does_not_make_a_member_is_not_taken()
    {
        var channelId = Guid.NewGuid();
        var (mallory, alice, bob) = (Device(1), Device(2), Device(3));
        var hub = new FakeVoiceHub(channelId, mallory, alice, bob);
        MembersAre([alice, bob], alice, bob);
        // Mallory's client ignores the list: with the lowest id she leads in
        // her own eyes, hands out her key and answers the others' requests
        // with their nonces.
        var malloryManager = new VoiceE2eeManager(mallory, hub.GetTransport(mallory.UserId));
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));

        await malloryManager.StartAsync(channelId, privateRoom: false);
        await aliceManager.StartAsync(channelId, privateRoom: true);
        await bobManager.StartAsync(channelId, privateRoom: true);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady && malloryManager.IsReady);
        await WaitUntilAsync(() => hub.DeliveredTo(bob.UserId).Any(message => message.FromUserId == mallory.UserId));

        // The members hold Alice's key, and none of hers.
        Assert.Equal(aliceManager.CurrentEpoch, bobManager.CurrentEpoch);
        Assert.NotEqual(malloryManager.CurrentEpoch, bobManager.CurrentEpoch);
        var fromMallory = malloryManager.EncryptFrame([6, 6, 6], 7);
        Assert.NotNull(fromMallory);
        Assert.False(bobManager.TryDecryptFrame(mallory.UserId, 7, fromMallory, out _));
        Assert.False(aliceManager.TryDecryptFrame(mallory.UserId, 7, fromMallory, out _));
        var fromAlice = aliceManager.EncryptFrame([1, 2, 3], 8);
        Assert.NotNull(fromAlice);
        Assert.True(bobManager.TryDecryptFrame(alice.UserId, 8, fromAlice, out _));
        Assert.False(malloryManager.TryDecryptFrame(alice.UserId, 8, fromAlice, out _));
        Assert.Empty(hub.DeliveredTo(mallory.UserId));

        await malloryManager.StopAsync();
        await aliceManager.StopAsync();
        await bobManager.StopAsync();
    }

    [Fact]
    public async Task While_the_list_does_not_hold_nobody_gets_a_key_and_everyone_is_told_why()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var channelId = Guid.NewGuid();
        var (alice, bob) = (Device(2), Device(3));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        const string problem = "Die Mitgliederliste dieses Raums ist nicht vom Besitzer signiert.";
        alice.SetRoomMembersInvalid(problem);
        bob.SetRoomMembersInvalid(problem);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId), clock);
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId), clock);

        await aliceManager.StartAsync(channelId, privateRoom: true);
        await bobManager.StartAsync(channelId, privateRoom: true);
        await Task.Delay(200);

        Assert.Empty(hub.DeliveredTo(alice.UserId));
        Assert.Empty(hub.DeliveredTo(bob.UserId));
        Assert.Equal(0, hub.Requests);
        Assert.False(aliceManager.IsReady);
        Assert.Null(aliceManager.EncryptFrame([1], 1));
        Assert.Null(aliceManager.SealScreenFrame([0xFF, 0xD8, 0xFF, 0xD9]));
        Assert.True(aliceManager.HasProblem);
        Assert.Equal(AppLocalization.Format(HaltedText, AppLocalization.Translate(problem)), aliceManager.StatusText);
        // The list says nothing about anyone: nobody is singled out.
        Assert.False(aliceManager.IsNotAdmitted(channelId, bob.UserId));

        // The user accepts the owner's changed identity, and the list holds.
        alice.SetRoomMembers(alice, bob);
        bob.SetRoomMembers(alice, bob);
        clock.Advance(VoiceE2eeManager.RoomMembersCheckSpacing);
        alice.RaiseDeviceKeysAccepted();
        bob.RaiseDeviceKeysAccepted();
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
    }

    [Fact]
    public async Task A_leader_that_cannot_check_the_members_hands_out_no_key()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var channelId = Guid.NewGuid();
        var (alice, bob) = (Device(2), Device(3));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        MembersAre([alice, bob], alice, bob);
        alice.RoomMembersUnreachable = true;
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId), clock);
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId), clock);

        await aliceManager.StartAsync(channelId, privateRoom: true);
        await bobManager.StartAsync(channelId, privateRoom: true);
        await WaitUntilAsync(() => hub.Requests > 0);
        await Task.Delay(200);

        // Bob asks, and Alice, who leads, answers nothing.
        Assert.Empty(hub.DeliveredTo(bob.UserId));
        Assert.False(bobManager.IsReady);
        Assert.True(aliceManager.HasProblem);
        Assert.Equal(
            AppLocalization.Format(HaltedText, AppLocalization.Translate("Die Mitgliederliste dieses Raums ist nicht prüfbar.")),
            aliceManager.StatusText);

        // Reachable again: asked once more after the spacing.
        alice.RoomMembersUnreachable = false;
        clock.Advance(VoiceE2eeManager.RoomMembersCheckSpacing);
        aliceManager.MaintainKeys();
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
    }

    [Fact]
    public async Task A_device_that_cannot_check_the_members_takes_no_key()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var channelId = Guid.NewGuid();
        var (alice, bob) = (Device(2), Device(3));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        MembersAre([alice, bob], alice, bob);
        bob.RoomMembersUnreachable = true;
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId), clock);
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId), clock);

        await bobManager.StartAsync(channelId, privateRoom: true);
        await aliceManager.StartAsync(channelId, privateRoom: true);
        await WaitUntilAsync(() => hub.DeliveredTo(bob.UserId).Count > 0);
        await Task.Delay(200);

        // Alice, the leader, hands Bob the key; whether she may, Bob cannot tell.
        Assert.False(bobManager.IsReady);
        Assert.True(bobManager.HasProblem);
        Assert.Equal(0, hub.Requests);

        bob.RoomMembersUnreachable = false;
        clock.Advance(VoiceE2eeManager.RoomMembersCheckSpacing);
        bobManager.MaintainKeys();
        await WaitUntilAsync(() => bobManager.IsReady && bobManager.CurrentEpoch == aliceManager.CurrentEpoch);

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
    }

    [Fact]
    public async Task Who_joins_with_the_code_during_the_call_gets_the_key_once_the_list_is_checked_again()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var channelId = Guid.NewGuid();
        var (alice, bob, carol) = (Device(2), Device(3), Device(4));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        MembersAre([alice, bob], alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId), clock);
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId), clock);
        await aliceManager.StartAsync(channelId, privateRoom: true);
        await bobManager.StartAsync(channelId, privateRoom: true);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);

        // Carol joins the room with its code, then its call: the list makes
        // her a member now, but nobody has looked yet.
        MembersAre([alice, bob, carol], alice, bob, carol);
        hub.AddMember(carol);
        var carolManager = new VoiceE2eeManager(carol, hub.GetTransport(carol.UserId), clock);
        await carolManager.StartAsync(channelId, privateRoom: true);
        hub.Announce(carol);
        await Task.Delay(200);

        // Within the spacing of the check made when they joined, the others
        // wait with the next one, and she gets nothing meanwhile.
        Assert.Empty(hub.DeliveredTo(carol.UserId));
        Assert.True(aliceManager.IsNotAdmitted(channelId, carol.UserId));

        clock.Advance(VoiceE2eeManager.RoomMembersCheckSpacing);
        hub.Announce(carol);
        await WaitUntilAsync(() => !aliceManager.IsNotAdmitted(channelId, carol.UserId));
        long sequence = 1;
        await WaitUntilAsync(() =>
        {
            var number = sequence++;
            return aliceManager.EncryptFrame([1], number) is { } frame &&
                   carolManager.TryDecryptFrame(alice.UserId, number, frame, out _) &&
                   bobManager.TryDecryptFrame(alice.UserId, number, frame, out _);
        });

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
        await carolManager.StopAsync();
    }

    [Fact]
    public async Task A_roster_that_keeps_changing_does_not_make_everyone_ask_again_and_again()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var channelId = Guid.NewGuid();
        var (mallory, alice, bob) = (Device(1), Device(2), Device(3));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        MembersAre([alice, bob], alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId), clock);
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId), clock);
        await aliceManager.StartAsync(channelId, privateRoom: true);
        await bobManager.StartAsync(channelId, privateRoom: true);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);
        var asked = alice.RoomMemberChecks;
        var epoch = aliceManager.CurrentEpoch;

        // Mallory, whom the server lets in, comes and goes, each time in a
        // new voice session: right after the check made on joining...
        hub.AddMember(mallory);
        await ComeAndGoAsync(hub, mallory);
        Assert.Equal(asked, alice.RoomMemberChecks);

        // ...and once its spacing is over: one more check for all of it.
        clock.Advance(VoiceE2eeManager.RoomMembersCheckSpacing);
        await ComeAndGoAsync(hub, mallory);
        await WaitUntilAsync(() => alice.RoomMemberChecks == asked + 1);
        await Task.Delay(200);
        Assert.Equal(asked + 1, alice.RoomMemberChecks);

        // Someone who never gets the key does not change it either.
        Assert.Equal(epoch, aliceManager.CurrentEpoch);
        Assert.Equal(epoch, bobManager.CurrentEpoch);
        Assert.Empty(hub.DeliveredTo(mallory.UserId));

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
    }

    [Fact]
    public async Task Whom_the_owner_removes_during_the_call_gets_no_further_key()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var channelId = Guid.NewGuid();
        var (alice, bob, carol) = (Device(2), Device(3), Device(4));
        var hub = new FakeVoiceHub(channelId, alice, bob, carol);
        MembersAre([alice, bob, carol], alice, bob, carol);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId), clock);
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId), clock);
        var carolManager = new VoiceE2eeManager(carol, hub.GetTransport(carol.UserId), clock);
        await aliceManager.StartAsync(channelId, privateRoom: true);
        await bobManager.StartAsync(channelId, privateRoom: true);
        await carolManager.StartAsync(channelId, privateRoom: true);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady && carolManager.IsReady);
        // Answers to requests made while joining are through.
        await Task.Delay(200);
        var epoch = aliceManager.CurrentEpoch;
        var toCarol = hub.DeliveredTo(carol.UserId).Count;

        // The owner removes Carol; the server keeps her in the call.
        MembersAre([alice, bob], alice, bob, carol);
        clock.Advance(VoiceE2eeManager.RoomMembersRefreshInterval);
        aliceManager.MaintainKeys();
        bobManager.MaintainKeys();
        carolManager.MaintainKeys();
        await WaitUntilAsync(() =>
            aliceManager.CurrentEpoch != epoch &&
            bobManager.IsReady &&
            bobManager.CurrentEpoch == aliceManager.CurrentEpoch &&
            carolManager.HasProblem);

        Assert.Equal(toCarol, hub.DeliveredTo(carol.UserId).Count);
        var frame = aliceManager.EncryptFrame([4, 2], 99);
        Assert.NotNull(frame);
        Assert.True(bobManager.TryDecryptFrame(alice.UserId, 99, frame, out _));
        Assert.False(carolManager.TryDecryptFrame(alice.UserId, 99, frame, out _));
        Assert.True(aliceManager.IsNotAdmitted(channelId, carol.UserId));
        // Her own app stops sending as well.
        Assert.Null(carolManager.EncryptFrame([1], 100));

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
        await carolManager.StopAsync();
    }

    [Fact]
    public async Task A_check_that_does_not_come_through_during_the_call_keeps_the_members_known()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var channelId = Guid.NewGuid();
        var (alice, bob) = (Device(2), Device(3));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        MembersAre([alice, bob], alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId), clock);
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId), clock);
        await aliceManager.StartAsync(channelId, privateRoom: true);
        await bobManager.StartAsync(channelId, privateRoom: true);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);
        var epoch = aliceManager.CurrentEpoch;
        var asked = alice.RoomMemberChecks;

        // A moment without the network must not silence the call.
        alice.RoomMembersUnreachable = true;
        clock.Advance(VoiceE2eeManager.RoomMembersRefreshInterval);
        aliceManager.MaintainKeys();
        await WaitUntilAsync(() => alice.RoomMemberChecks > asked);
        await Task.Delay(200);

        Assert.True(aliceManager.IsReady);
        Assert.False(aliceManager.HasProblem);
        Assert.Equal(epoch, aliceManager.CurrentEpoch);
        var frame = aliceManager.EncryptFrame([5], 5);
        Assert.NotNull(frame);
        Assert.True(bobManager.TryDecryptFrame(alice.UserId, 5, frame, out _));

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
    }

    [Fact]
    public async Task In_a_public_room_everyone_in_the_call_gets_the_key_as_before()
    {
        var channelId = Guid.NewGuid();
        var (alice, bob, carol) = (Device(2), Device(3), Device(4));
        var hub = new FakeVoiceHub(channelId, alice, bob, carol);
        // What a private room's list would say plays no part here.
        MembersAre([alice, bob], alice, bob, carol);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));
        var carolManager = new VoiceE2eeManager(carol, hub.GetTransport(carol.UserId));

        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await carolManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady && carolManager.IsReady);

        var frame = aliceManager.EncryptFrame([3, 2, 1], 1);
        Assert.NotNull(frame);
        Assert.True(carolManager.TryDecryptFrame(alice.UserId, 1, frame, out _));
        Assert.NotEmpty(hub.DeliveredTo(carol.UserId));
        Assert.False(aliceManager.IsNotAdmitted(channelId, carol.UserId));
        Assert.Equal(0, alice.RoomMemberChecks + bob.RoomMemberChecks + carol.RoomMemberChecks);

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
        await carolManager.StopAsync();
    }

    private static FakeVoiceCrypto Device(int number) => new(new Guid($"00000000-0000-0000-0000-{number:D12}"));

    /// <summary>What each of <paramref name="devices"/> finds when it checks the room's list.</summary>
    private static void MembersAre(FakeVoiceCrypto[] members, params FakeVoiceCrypto[] devices)
    {
        foreach (var device in devices)
        {
            device.SetRoomMembers(members);
        }
    }

    /// <summary>Joins <paramref name="participant"/> again and again, each time in a new voice session.</summary>
    private static async Task ComeAndGoAsync(FakeVoiceHub hub, FakeVoiceCrypto participant)
    {
        for (var round = 0; round < 20; round++)
        {
            hub.Rejoin(participant);
            await Task.Delay(5);
        }

        await Task.Delay(200);
    }
}

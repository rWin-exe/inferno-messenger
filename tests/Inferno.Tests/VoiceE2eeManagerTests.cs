using System.Collections.Concurrent;
using System.Security.Cryptography;
using Inferno.Client.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class VoiceE2eeManagerTests
{
    [Fact]
    public async Task LeaderDistributesKey_AndBothSidesEncryptAndDecryptFrames()
    {
        var channelId = Guid.NewGuid();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));

        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);
        var safetyNumber = aliceManager.SafetyNumber;
        Assert.NotNull(safetyNumber);
        Assert.Equal(safetyNumber, bobManager.SafetyNumber);

        var opus = new byte[] { 0xF8, 1, 2, 3, 4, 5 };
        var aliceFrame = aliceManager.EncryptFrame(opus, 11);
        Assert.NotNull(aliceFrame);
        Assert.True(bobManager.TryDecryptFrame(alice.UserId, 11, aliceFrame, out var alicePlain));
        Assert.Equal(opus, alicePlain);
        Assert.False(aliceManager.TryDecryptFrame(alice.UserId, 12, aliceFrame, out _));

        var bobFrame = bobManager.EncryptFrame(opus, 12);
        Assert.NotNull(bobFrame);
        Assert.True(aliceManager.TryDecryptFrame(bob.UserId, 12, bobFrame, out var bobPlain));
        Assert.Equal(opus, bobPlain);

        // The relay names the speaker of a frame by its number in the room
        // (the order of joining here); 0 is a Pong's, and nobody has 3.
        Assert.True(bobManager.TryGetSpeaker(1, out var speaker));
        Assert.Equal(alice.UserId, speaker);
        Assert.True(aliceManager.TryGetSpeaker(2, out speaker));
        Assert.Equal(bob.UserId, speaker);
        Assert.False(bobManager.TryGetSpeaker(0, out _));
        Assert.False(bobManager.TryGetSpeaker(3, out _));

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
        Assert.False(bobManager.TryGetSpeaker(1, out _));
    }

    [Fact]
    public async Task The_Voice_Safety_Number_Has_One_Fingerprint_Per_Member_As_In_A_Whisper()
    {
        var channelId = Guid.NewGuid();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);

        var lines = aliceManager.SafetyNumber!.Split('\n');
        Assert.Equal(bobManager.SafetyNumber, aliceManager.SafetyNumber);
        Assert.Equal(2, lines.Length);

        // The same fingerprints a whisper between the two shows.
        var whisper = E2eeService.SafetyNumberOf(
            alice.UserId, alice.Device.AccountIdentityKey, bob.UserId, bob.Device.AccountIdentityKey).Split("  /  ");
        Assert.EndsWith(": " + whisper[0], lines[0], StringComparison.Ordinal);
        Assert.EndsWith(": " + whisper[1], lines[1], StringComparison.Ordinal);

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
    }

    [Fact]
    public async Task A_Key_Request_Is_Answered_Only_For_The_Member_Who_Asked()
    {
        var channelId = Guid.NewGuid();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var carol = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000003"));
        var hub = new FakeVoiceHub(channelId, alice, bob, carol);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));
        var carolManager = new VoiceE2eeManager(carol, hub.GetTransport(carol.UserId));
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await carolManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady && carolManager.IsReady);
        var carolBefore = hub.DeliveredTo(carol.UserId).Count;
        var bobBefore = hub.DeliveredTo(bob.UserId).Count;

        await hub.GetTransport(bob.UserId).RequestVoiceKeyAsync(channelId, VoiceE2eeCrypto.NewRequestNonce());
        await WaitUntilAsync(() => hub.DeliveredTo(bob.UserId).Count > bobBefore);

        Assert.Equal(carolBefore, hub.DeliveredTo(carol.UserId).Count);

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
        await carolManager.StopAsync();
    }

    [Fact]
    public async Task A_Resend_That_Fails_Keeps_The_Epoch_Everyone_Already_Has()
    {
        var channelId = Guid.NewGuid();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);

        // Bob asks again while every delivery is refused (rate limited).
        hub.FailSends = true;
        await hub.GetTransport(bob.UserId).RequestVoiceKeyAsync(channelId, VoiceE2eeCrypto.NewRequestNonce());
        await Task.Delay(TimeSpan.FromSeconds(3));

        Assert.True(aliceManager.IsReady);
        var frame = aliceManager.EncryptFrame(new byte[] { 0xF8, 1, 2 }, 77);
        Assert.NotNull(frame);
        Assert.True(bobManager.TryDecryptFrame(alice.UserId, 77, frame, out _));

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
    }

    [Fact]
    public async Task A_Member_Without_A_Device_Gets_No_Key_And_The_Others_Talk_On()
    {
        // Every call is encrypted. A member the server lists without a
        // device cannot get the key; it used to stop the key for everyone.
        var channelId = Guid.NewGuid();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var carol = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000003"));
        var hub = new FakeVoiceHub(channelId, alice, bob, carol);
        hub.SetWithoutDevice(bob.UserId);

        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var carolManager = new VoiceE2eeManager(carol, hub.GetTransport(carol.UserId));
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await carolManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && carolManager.IsReady);

        var frame = aliceManager.EncryptFrame([1, 2, 3], 1);
        Assert.NotNull(frame);
        Assert.True(carolManager.TryDecryptFrame(alice.UserId, 1, frame, out var opus));
        Assert.Equal([1, 2, 3], opus);
        Assert.Empty(hub.DeliveredTo(bob.UserId));
        Assert.False(aliceManager.HasProblem);
        Assert.Equal(VoiceE2eeManager.ActiveText, aliceManager.StatusText);

        await aliceManager.StopAsync();
        await carolManager.StopAsync();
    }

    [Fact]
    public async Task Screen_Images_Open_Only_In_The_Call_And_Only_Newer_Ones()
    {
        var channelId = Guid.NewGuid();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);

        byte[] image = [0xFF, 0xD8, 7, 0xFF, 0xD9];
        var first = aliceManager.SealScreenFrame(image);
        var second = aliceManager.SealScreenFrame(image);
        Assert.NotNull(first);
        Assert.NotNull(second);

        Assert.Equal(ScreenFrameOpen.Opened, bobManager.TryOpenScreenFrame(alice.UserId, second, out var opened));
        Assert.Equal(image, opened);
        // An earlier image passed off as current, or the same one again.
        Assert.Equal(ScreenFrameOpen.Stale, bobManager.TryOpenScreenFrame(alice.UserId, first, out _));
        Assert.Equal(ScreenFrameOpen.Stale, bobManager.TryOpenScreenFrame(alice.UserId, second, out _));
        // Bound to the sharer: it does not open as somebody else's image.
        Assert.Equal(ScreenFrameOpen.NoKey, bobManager.TryOpenScreenFrame(bob.UserId, aliceManager.SealScreenFrame(image)!, out _));

        // Out of the call no key opens it, and nothing is sealed.
        await bobManager.StopAsync();
        Assert.Equal(ScreenFrameOpen.NoKey, bobManager.TryOpenScreenFrame(alice.UserId, aliceManager.SealScreenFrame(image)!, out _));
        Assert.Null(bobManager.SealScreenFrame(image));

        await aliceManager.StopAsync();
    }

    [Fact]
    public async Task Waiting_For_A_Key_Turns_Into_A_Problem_With_The_Leaders_Name()
    {
        var channelId = Guid.NewGuid();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var hub = new FakeVoiceHub(channelId, alice, bob) { DropRequests = true };
        // Alice never hands out a key: Bob waits.
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId), clock);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => bobManager.StatusText.Contains("Warte auf den Schlüssel", StringComparison.Ordinal));
        Assert.False(bobManager.HasProblem);

        clock.Advance(VoiceE2eeManager.KeyWaitGrace);

        Assert.True(bobManager.HasProblem);
        Assert.Contains("Kein Schlüssel von " + alice.UserId.ToString("N")[..6], bobManager.StatusText, StringComparison.Ordinal);
        Assert.False(bobManager.IsReady);
        Assert.Null(bobManager.EncryptFrame([1, 2, 3], 1));

        await bobManager.StopAsync();
        Assert.False(bobManager.HasProblem);
    }

    [Fact]
    public async Task ThirdParticipant_ForcesRosterRotation_AndCanTalkToBoth()
    {
        var channelId = Guid.NewGuid();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var carol = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000003"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);
        var previousSafetyNumber = aliceManager.SafetyNumber;

        hub.AddMember(carol);
        var carolManager = new VoiceE2eeManager(carol, hub.GetTransport(carol.UserId));
        await carolManager.StartAsync(channelId, privateRoom: false);
        hub.Announce(carol);
        // "Ready" alone also holds while Bob still has the key of the two:
        // wait until all three agree on the roster.
        await WaitUntilAsync(() =>
            aliceManager.IsReady && bobManager.IsReady && carolManager.IsReady &&
            aliceManager.SafetyNumber is { } agreed &&
            agreed == bobManager.SafetyNumber &&
            agreed == carolManager.SafetyNumber);
        Assert.NotEqual(previousSafetyNumber, aliceManager.SafetyNumber);
        // The newcomer's number in the room names her to the others.
        Assert.True(aliceManager.TryGetSpeaker((ushort)hub.IndexOf(carol.UserId), out var newcomer));
        Assert.Equal(carol.UserId, newcomer);

        var opus = new byte[] { 1, 9, 8, 7 };
        var frame = carolManager.EncryptFrame(opus, 99);
        Assert.NotNull(frame);
        Assert.True(aliceManager.TryDecryptFrame(carol.UserId, 99, frame, out var fromAlice));
        Assert.True(bobManager.TryDecryptFrame(carol.UserId, 99, frame, out var fromBob));
        Assert.Equal(opus, fromAlice);
        Assert.Equal(opus, fromBob);

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
        await carolManager.StopAsync();
    }

    [Fact]
    public async Task Replayed_Frames_Are_Dropped_But_Reordering_Is_Tolerated()
    {
        var channelId = Guid.NewGuid();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);

        var first = aliceManager.EncryptFrame([1, 2, 3], 1_000)!;
        var second = aliceManager.EncryptFrame([4, 5, 6], 1_001)!;
        Assert.True(bobManager.TryDecryptFrame(alice.UserId, 1_001, second, out _));
        Assert.True(bobManager.TryDecryptFrame(alice.UserId, 1_000, first, out _));

        // The relay (or anyone holding the relay key) sends them again.
        Assert.False(bobManager.TryDecryptFrame(alice.UserId, 1_000, first, out _));
        Assert.False(bobManager.TryDecryptFrame(alice.UserId, 1_001, second, out _));

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
    }

    [Fact]
    public async Task Superseded_Epoch_Keys_Expire_After_A_Short_Grace_Period()
    {
        var channelId = Guid.NewGuid();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var carol = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000003"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId), clock);
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);
        var oldEpochFrames = new[]
        {
            aliceManager.EncryptFrame([1], 500)!,
            aliceManager.EncryptFrame([2], 501)!
        };
        var oldSafetyNumber = bobManager.SafetyNumber;

        // A new participant rotates the epoch.
        hub.AddMember(carol);
        var carolManager = new VoiceE2eeManager(carol, hub.GetTransport(carol.UserId));
        await carolManager.StartAsync(channelId, privateRoom: false);
        hub.Announce(carol);
        await WaitUntilAsync(() => bobManager.IsReady && bobManager.SafetyNumber != oldSafetyNumber);

        // Frames still in flight under the old key are accepted for a moment ...
        Assert.True(bobManager.TryDecryptFrame(alice.UserId, 500, oldEpochFrames[0], out _));

        // ... but not once the grace period is over.
        clock.Advance(VoiceE2eeManager.SupersededEpochGrace + TimeSpan.FromSeconds(1));
        Assert.False(bobManager.TryDecryptFrame(alice.UserId, 501, oldEpochFrames[1], out _));

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
        await carolManager.StopAsync();
    }

    [Fact]
    public async Task The_Leader_Replaces_The_Key_Regularly_And_Everyone_Switches_Without_A_Gap()
    {
        var channelId = Guid.NewGuid();
        var aliceClock = new ManualClock(DateTimeOffset.UtcNow);
        var bobClock = new ManualClock(DateTimeOffset.UtcNow);
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId), aliceClock);
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId), bobClock);
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);
        // The epoch a frame goes out under now (Alice leads: every key is hers).
        Guid SendsUnder(VoiceE2eeManager manager, FakeVoiceCrypto sender, byte opus, long sequence) =>
            Epoch(alice, channelId, sender.UserId, sequence, manager.EncryptFrame([opus], sequence));
        var first = SendsUnder(aliceManager, alice, 1, 100);
        Assert.Equal(first, SendsUnder(bobManager, bob, 1, 200));
        var oldFrame = aliceManager.EncryptFrame([2], 101)!;
        var lateOldFrame = aliceManager.EncryptFrame([2], 106)!;

        // Nothing happens before the interval is over.
        aliceClock.Advance(VoiceE2eeManager.RekeyInterval - TimeSpan.FromSeconds(1));
        aliceManager.MaintainKeys();
        await Task.Delay(200);
        Assert.Equal(first, SendsUnder(aliceManager, alice, 3, 102));

        aliceClock.Advance(TimeSpan.FromSeconds(2));
        aliceManager.MaintainKeys();

        // Both hold the new key (Bob once he has opened it) ...
        await WaitUntilAsync(() => aliceManager.CurrentEpoch != first && bobManager.CurrentEpoch != first);

        // ... the leader keeps sending under the old key for a moment ...
        Assert.Equal(first, SendsUnder(aliceManager, alice, 5, 103));

        // ... and so does the member who already has the new one.
        Assert.Equal(first, SendsUnder(bobManager, bob, 6, 301));

        aliceClock.Advance(VoiceE2eeManager.RekeySwitchDelay + TimeSpan.FromMilliseconds(1));
        bobClock.Advance(VoiceE2eeManager.RekeySwitchDelay + TimeSpan.FromMilliseconds(1));
        var second = SendsUnder(aliceManager, alice, 7, 104);
        Assert.NotEqual(first, second);
        Assert.Equal(second, SendsUnder(bobManager, bob, 8, 302));
        var newFrame = aliceManager.EncryptFrame([9], 105)!;
        Assert.True(bobManager.TryDecryptFrame(alice.UserId, 105, newFrame, out _));

        // The old key opens frames for the grace period only, then it is gone.
        Assert.True(bobManager.TryDecryptFrame(alice.UserId, 101, oldFrame, out _));
        bobClock.Advance(VoiceE2eeManager.SupersededEpochGrace + TimeSpan.FromSeconds(1));
        bobManager.MaintainKeys();
        Assert.False(bobManager.TryDecryptFrame(alice.UserId, 106, lateOldFrame, out _));

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
    }

    [Fact]
    public async Task A_New_Participant_Switches_The_Key_At_Once()
    {
        var channelId = Guid.NewGuid();
        var aliceClock = new ManualClock(DateTimeOffset.UtcNow);
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var carol = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000003"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId), aliceClock);
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);
        var first = Epoch(alice, channelId, alice.UserId, 100, aliceManager.EncryptFrame([1], 100));

        hub.AddMember(carol);
        var carolManager = new VoiceE2eeManager(carol, hub.GetTransport(carol.UserId));
        await carolManager.StartAsync(channelId, privateRoom: false);
        hub.Announce(carol);
        await WaitUntilAsync(() => carolManager.IsReady);

        // No switch delay with the clock standing still: what follows is not
        // for the old roster.
        Assert.NotEqual(first, Epoch(alice, channelId, alice.UserId, 101, aliceManager.EncryptFrame([2], 101)));

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
        await carolManager.StopAsync();
    }

    /// <summary>
    /// The epoch <paramref name="sender"/>'s <paramref name="frame"/> went out
    /// under. A frame names its epoch by two bytes only, which two epochs may
    /// share, so this does what a receiver does: it tries the key of every
    /// epoch with that tag (here every key <paramref name="leader"/> handed out).
    /// </summary>
    private static Guid Epoch(FakeVoiceCrypto leader, Guid channelId, Guid sender, long sequence, byte[]? frame)
    {
        Assert.NotNull(frame);
        Assert.True(VoiceE2eeCrypto.TryReadEpochTag(frame, out var tag));
        var plaintext = new byte[VoiceE2eeCrypto.MaxFrameOpusSize];
        var opened = new List<Guid>();
        foreach (var (epoch, key) in leader.HandedOut)
        {
            if (VoiceE2eeCrypto.EpochTag(epoch) != tag)
            {
                continue;
            }

            using var cipher = VoiceE2eeCrypto.CreateFrameCipher(key, channelId, epoch, sender);
            if (VoiceE2eeCrypto.TryDecryptFrame(frame, cipher, channelId, epoch, sender, sequence, plaintext, out _))
            {
                opened.Add(epoch);
            }
        }

        return Assert.Single(opened);
    }

    [Fact]
    public async Task Two_Epochs_With_The_Same_Tag_Are_Both_Tried()
    {
        // A frame names its epoch by two bytes. Two epochs a member holds at
        // the same time may share them; each key is tried then, and the tag
        // of the AEAD decides.
        var channelId = Guid.NewGuid();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        // Bob's clock stands still: the older epoch stays within its grace period.
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId), new ManualClock(DateTimeOffset.UtcNow));
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);

        // Alice's device hands Bob two more epochs, one after the other,
        // whose tags collide.
        var (older, newer) = EpochsWithTheSameTag();
        var olderKey = RandomNumberGenerator.GetBytes(32);
        var newerKey = RandomNumberGenerator.GetBytes(32);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Deliver(older, olderKey, now + 1_000);
        Deliver(newer, newerKey, now + 2_000);

        // A frame of each. Whichever key Bob tries first, it fails on one of
        // the two frames, and the other key has to open it.
        var fromOlder = Seal(olderKey, older, 1_000, 1);
        var fromNewer = Seal(newerKey, newer, 1_001, 2);
        Assert.True(VoiceE2eeCrypto.TryReadEpochTag(fromOlder, out var olderTag));
        Assert.True(VoiceE2eeCrypto.TryReadEpochTag(fromNewer, out var newerTag));
        Assert.Equal(olderTag, newerTag);
        Assert.True(bobManager.TryDecryptFrame(alice.UserId, 1_000, fromOlder, out var olderOpus));
        Assert.True(bobManager.TryDecryptFrame(alice.UserId, 1_001, fromNewer, out var newerOpus));
        Assert.Equal([1], olderOpus);
        Assert.Equal([2], newerOpus);

        // The tag alone opens nothing: not under a key Bob was never given,
        // nor once more.
        Assert.False(bobManager.TryDecryptFrame(alice.UserId, 1_002, Seal(RandomNumberGenerator.GetBytes(32), newer, 1_002, 3), out _));
        Assert.False(bobManager.TryDecryptFrame(alice.UserId, 1_001, fromNewer, out _));

        await aliceManager.StopAsync();
        await bobManager.StopAsync();

        void Deliver(Guid epoch, byte[] key, long createdAtUnixMs)
        {
            var rosterHash = VoiceE2eeCrypto.ComputeRosterHash(hub.Peers().SelectMany(peer => peer.Devices.Select(device =>
                new VoiceRosterEntry(peer.UserId, device.DeviceId, device.PublicKey, peer.SessionId))));
            var delivery = alice.CreateVoiceKeyDeliveries(channelId, epoch, createdAtUnixMs, rosterHash, key, hub.Peers())
                .Single(item => item.TargetUserId == bob.UserId);
            hub.GetTransport(bob.UserId).RaiseKeyReceived(new VoiceKeyReceivedDto(channelId, alice.UserId, delivery.Envelope));
        }

        byte[] Seal(byte[] key, Guid epoch, long sequence, byte opus)
        {
            using var cipher = VoiceE2eeCrypto.CreateFrameCipher(key, channelId, epoch, alice.UserId);
            return VoiceE2eeCrypto.EncryptFrame(cipher, channelId, epoch, alice.UserId, sequence, [opus]);
        }
    }

    /// <summary>
    /// Two epoch ids with the same tag: random ones until two collide, after
    /// about 320 on average for two bytes.
    /// </summary>
    private static (Guid First, Guid Second) EpochsWithTheSameTag()
    {
        var seen = new Dictionary<ushort, Guid>();
        while (true)
        {
            var epoch = Guid.NewGuid();
            var tag = VoiceE2eeCrypto.EpochTag(epoch);
            if (seen.TryGetValue(tag, out var earlier))
            {
                return (earlier, epoch);
            }

            seen[tag] = epoch;
        }
    }

    [Fact]
    public async Task An_Old_Key_Envelope_Replayed_After_A_Rejoin_Is_Rejected()
    {
        var channelId = Guid.NewGuid();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var carol = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000003"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);
        var pairSafetyNumber = bobManager.SafetyNumber;
        var firstEnvelope = hub.DeliveredTo(bob.UserId)[0];
        // Audio of the first epoch that the relay kept back from Bob.
        var withheldFrame = aliceManager.EncryptFrame([4, 5, 6], 501)!;

        // Carol joins and leaves: the roster is the first epoch's again, but
        // under a newer epoch.
        hub.AddMember(carol);
        var carolManager = new VoiceE2eeManager(carol, hub.GetTransport(carol.UserId));
        await carolManager.StartAsync(channelId, privateRoom: false);
        hub.Announce(carol);
        await WaitUntilAsync(() => bobManager.IsReady && bobManager.SafetyNumber != pairSafetyNumber);
        await carolManager.StopAsync();
        hub.RemoveMember(carol);
        await WaitUntilAsync(() =>
            aliceManager.IsReady && aliceManager.SafetyNumber == pairSafetyNumber &&
            bobManager.IsReady && bobManager.SafetyNumber == pairSafetyNumber);

        // Bob reconnects, and the relay hands him the first envelope again.
        await bobManager.StopAsync();
        hub.Rejoin(bob);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => bobManager.IsReady);
        hub.GetTransport(bob.UserId).RaiseKeyReceived(firstEnvelope);

        Assert.False(bobManager.TryDecryptFrame(alice.UserId, 501, withheldFrame, out _));
        var current = aliceManager.EncryptFrame([7], 502)!;
        Assert.True(bobManager.TryDecryptFrame(alice.UserId, 502, current, out _));

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
    }

    [Fact]
    public async Task An_Old_Key_Envelope_Replayed_After_An_App_Restart_Is_Rejected()
    {
        // Same attack as above, but Bob's app restarts in between: the
        // freshness state has to come back from disk.
        var channelId = Guid.NewGuid();
        var store = new MemoryEnvelopeStore();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var carol = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000003"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId), envelopeStore: store);
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);
        var pairSafetyNumber = bobManager.SafetyNumber;
        var firstEnvelope = hub.DeliveredTo(bob.UserId)[0];
        var withheldFrame = aliceManager.EncryptFrame([4, 5, 6], 501)!;

        hub.AddMember(carol);
        var carolManager = new VoiceE2eeManager(carol, hub.GetTransport(carol.UserId));
        await carolManager.StartAsync(channelId, privateRoom: false);
        hub.Announce(carol);
        await WaitUntilAsync(() => bobManager.IsReady && bobManager.SafetyNumber != pairSafetyNumber);
        await carolManager.StopAsync();
        hub.RemoveMember(carol);
        await WaitUntilAsync(() =>
            aliceManager.IsReady && aliceManager.SafetyNumber == pairSafetyNumber &&
            bobManager.IsReady && bobManager.SafetyNumber == pairSafetyNumber);

        // Bob's app restarts. The relay keeps the current key from him and
        // hands him the first envelope instead, the only one he gets.
        await bobManager.StopAsync();
        hub.DropRequests = true;
        var restarted = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId), envelopeStore: store);
        await restarted.StartAsync(channelId, privateRoom: false);
        hub.GetTransport(bob.UserId).RaiseKeyReceived(firstEnvelope);
        await Task.Delay(100);

        Assert.False(restarted.IsReady);
        Assert.False(restarted.TryDecryptFrame(alice.UserId, 501, withheldFrame, out _));

        await aliceManager.StopAsync();
        await restarted.StopAsync();
    }

    [Fact]
    public async Task A_Device_That_Does_Not_Know_The_Leader_Takes_Only_A_Key_It_Asked_For()
    {
        // As above, but Bob's app keeps no record of Alice's device (a new
        // installation, or the record was evicted). The relay hands him the
        // first epoch's envelope together with that epoch's roster.
        var channelId = Guid.NewGuid();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var carol = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000003"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);
        var pairSafetyNumber = bobManager.SafetyNumber;
        var firstEnvelope = hub.DeliveredTo(bob.UserId).Last();
        var withheldFrame = aliceManager.EncryptFrame([4, 5, 6], 601)!;

        hub.AddMember(carol);
        var carolManager = new VoiceE2eeManager(carol, hub.GetTransport(carol.UserId));
        await carolManager.StartAsync(channelId, privateRoom: false);
        hub.Announce(carol);
        await WaitUntilAsync(() => bobManager.IsReady && bobManager.SafetyNumber != pairSafetyNumber);
        await carolManager.StopAsync();
        hub.RemoveMember(carol);
        await WaitUntilAsync(() =>
            aliceManager.IsReady && aliceManager.SafetyNumber == pairSafetyNumber &&
            bobManager.IsReady && bobManager.SafetyNumber == pairSafetyNumber);
        await bobManager.StopAsync();

        // Bob starts from nothing; his requests do not get through.
        hub.DropRequests = true;
        var fresh = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));
        await fresh.StartAsync(channelId, privateRoom: false);
        hub.GetTransport(bob.UserId).RaiseKeyReceived(firstEnvelope);

        // Nor does a key Alice made for a request Bob never sent.
        var foreignAnswer = alice.CreateVoiceKeyDeliveries(
            channelId,
            Guid.NewGuid(),
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            VoiceE2eeCrypto.ComputeRosterHash(hub.Peers().SelectMany(peer => peer.Devices.Select(device =>
                new VoiceRosterEntry(peer.UserId, device.DeviceId, device.PublicKey, peer.SessionId)))),
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(32),
            hub.Peers(),
            VoiceE2eeCrypto.NewRequestNonce()).Single(delivery => delivery.TargetUserId == bob.UserId);
        hub.GetTransport(bob.UserId).RaiseKeyReceived(new VoiceKeyReceivedDto(channelId, alice.UserId, foreignAnswer.Envelope));
        await Task.Delay(100);

        Assert.False(fresh.IsReady);
        Assert.False(fresh.TryDecryptFrame(alice.UserId, 601, withheldFrame, out _));

        // Once a request gets through, Alice answers it with her current key.
        hub.DropRequests = false;
        hub.GetTransport(bob.UserId).RaiseKeyReceived(firstEnvelope);
        await WaitUntilAsync(() => fresh.IsReady);
        var current = aliceManager.EncryptFrame([7], 602)!;
        Assert.True(fresh.TryDecryptFrame(alice.UserId, 602, current, out _));
        Assert.False(fresh.TryDecryptFrame(alice.UserId, 601, withheldFrame, out _));

        // From then on the leader's new epochs come without being asked.
        hub.AddMember(carol);
        var carolAgain = new VoiceE2eeManager(carol, hub.GetTransport(carol.UserId));
        await carolAgain.StartAsync(channelId, privateRoom: false);
        hub.Announce(carol);
        await WaitUntilAsync(() => fresh.IsReady && fresh.SafetyNumber != pairSafetyNumber && carolAgain.IsReady);
        var withCarol = aliceManager.EncryptFrame([8], 603)!;
        Assert.True(fresh.TryDecryptFrame(alice.UserId, 603, withCarol, out _));

        await aliceManager.StopAsync();
        await fresh.StopAsync();
        await carolAgain.StopAsync();
    }

    [Fact]
    public async Task Envelopes_That_Answer_No_Request_Do_Not_Make_A_Device_Ask_Forever()
    {
        // Bob has never seen Alice's device, and what reaches him never
        // carries the nonce of one of his requests: the server swallows
        // the answers and hands him the unsolicited envelope again.
        var channelId = Guid.NewGuid();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001")) { AnswersWithoutNonce = true };
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => hub.DeliveredTo(bob.UserId).Count > 0);
        var unsolicited = hub.DeliveredTo(bob.UserId)[0];

        // Over a real connection her answers arrive after the round of
        // requests that asked for them, and each one started the next round.
        // The test hands Bob such late answers until he gives up.
        for (var index = 0; index <= VoiceE2eeManager.MaxUnprovenKeys && !bobManager.HasProblem; index++)
        {
            hub.GetTransport(bob.UserId).RaiseKeyReceived(unsolicited);
        }

        Assert.True(bobManager.HasProblem);
        Assert.Contains("nicht nachweisbar frisch", bobManager.StatusText, StringComparison.Ordinal);
        Assert.False(bobManager.IsReady);

        // A round of retries under way stops at its next turn (at most one
        // request already on its way); after that further answers no longer
        // make Bob ask.
        await Task.Delay(TimeSpan.FromSeconds(1));
        var requests = hub.Requests;
        for (var index = 0; index < 5; index++)
        {
            hub.GetTransport(bob.UserId).RaiseKeyReceived(unsolicited);
        }

        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.False(bobManager.IsReady);
        Assert.Equal(requests, hub.Requests);

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
    }

    private sealed class MemoryEnvelopeStore : IVoiceEnvelopeStore
    {
        private Dictionary<(Guid Channel, Guid User, Guid Device), long> _entries = [];

        public IReadOnlyDictionary<(Guid Channel, Guid User, Guid Device), long> Load() =>
            new Dictionary<(Guid Channel, Guid User, Guid Device), long>(_entries);

        public void Save(IReadOnlyDictionary<(Guid Channel, Guid User, Guid Device), long> entries) =>
            _entries = new Dictionary<(Guid Channel, Guid User, Guid Device), long>(entries);
    }

    [Fact]
    public async Task A_Member_Who_Comes_Back_Gets_A_New_Epoch_And_Old_Frames_Are_Not_Accepted_Again()
    {
        var channelId = Guid.NewGuid();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);
        var frame = aliceManager.EncryptFrame([1, 2, 3], 1_000)!;
        Assert.True(bobManager.TryDecryptFrame(alice.UserId, 1_000, frame, out _));

        // A quick reconnect: the same members and devices, but a new voice
        // session, and with it a new epoch. Handing out the old one again
        // would let the relay replay what Bob has already heard.
        var before = hub.DeliveredTo(bob.UserId);
        await bobManager.StopAsync();
        hub.Rejoin(bob);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => bobManager.IsReady);
        var after = hub.DeliveredTo(bob.UserId);
        Assert.True(after.Count > before.Count);
        Assert.DoesNotContain(after[^1].Envelope, before.Select(message => message.Envelope));

        Assert.False(bobManager.TryDecryptFrame(alice.UserId, 1_000, frame, out _));
        var next = aliceManager.EncryptFrame([4], 1_001)!;
        Assert.True(bobManager.TryDecryptFrame(alice.UserId, 1_001, next, out _));

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
    }

    [Fact]
    public async Task A_Member_Gets_Its_Send_Key_Back_When_The_Leader_Sends_The_Same_Epoch_Again()
    {
        var channelId = Guid.NewGuid();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var carol = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000003"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);

        // Only Bob sees Carol come and go; Alice keeps the epoch. Bob drops
        // his send key while the roster differs.
        hub.DropRequests = true;
        hub.AddMember(carol);
        hub.Notify(bob.UserId, carol, inChannel: true);
        await WaitUntilAsync(() => !bobManager.IsReady);
        hub.RemoveMember(carol, notify: false);
        hub.Notify(bob.UserId, carol, inChannel: false);
        hub.DropRequests = false;

        // Alice answers his request with the epoch he still holds.
        await WaitUntilAsync(() => bobManager.IsReady);
        var frame = bobManager.EncryptFrame([1, 2, 3], 50)!;
        Assert.NotNull(frame);
        Assert.True(aliceManager.TryDecryptFrame(bob.UserId, 50, frame, out _));

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
    }

    [Fact]
    public async Task A_Leader_Whose_Key_Could_Not_Be_Wrapped_Does_Not_Send_With_It()
    {
        var channelId = Guid.NewGuid();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001")) { FailDeliveries = true };
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));

        await aliceManager.StartAsync(channelId, privateRoom: false);
        Assert.False(aliceManager.IsReady);
        Assert.Null(aliceManager.EncryptFrame([1, 2, 3], 1));

        // Bob's request for a key makes Alice try again.
        alice.FailDeliveries = false;
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);
        var frame = aliceManager.EncryptFrame([1, 2, 3], 2)!;
        Assert.True(bobManager.TryDecryptFrame(alice.UserId, 2, frame, out _));

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
    }

    [Fact]
    public async Task The_Newest_Envelope_Of_An_Earlier_Run_Is_Not_Accepted_Again()
    {
        // After a restart nothing remembers which frames of the last epoch
        // were already played. A relay that hands that epoch out again (it
        // is the newest one this device has seen) could replay them.
        var channelId = Guid.NewGuid();
        var store = new MemoryEnvelopeStore();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId), envelopeStore: store);
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);
        var newestEnvelope = hub.DeliveredTo(bob.UserId)[^1];
        var heard = aliceManager.EncryptFrame([4, 5, 6], 501)!;
        Assert.True(bobManager.TryDecryptFrame(alice.UserId, 501, heard, out _));

        await bobManager.StopAsync();
        hub.DropRequests = true;
        var restarted = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId), envelopeStore: store);
        await restarted.StartAsync(channelId, privateRoom: false);
        hub.GetTransport(bob.UserId).RaiseKeyReceived(newestEnvelope);
        await Task.Delay(100);

        Assert.False(restarted.IsReady);
        Assert.False(restarted.TryDecryptFrame(alice.UserId, 501, heard, out _));

        // The real rejoin brings a new epoch, and that one is accepted.
        hub.DropRequests = false;
        hub.Rejoin(bob);
        await WaitUntilAsync(() => restarted.IsReady);
        var fresh = aliceManager.EncryptFrame([7], 502)!;
        Assert.True(restarted.TryDecryptFrame(alice.UserId, 502, fresh, out _));

        await aliceManager.StopAsync();
        await restarted.StopAsync();
    }

    [Fact]
    public async Task A_Leader_Whose_Clock_Went_Back_Still_Hands_Out_A_Newer_Epoch_After_A_Restart()
    {
        var channelId = Guid.NewGuid();
        var store = new MemoryEnvelopeStore();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var now = DateTimeOffset.UtcNow;
        var aliceManager = new VoiceE2eeManager(
            alice, hub.GetTransport(alice.UserId), new ManualClock(now), store);
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);

        // Alice's app restarts with a clock an hour behind. Members reject
        // envelopes older than the newest one of her device: without the
        // remembered time the room stayed silent until the hour had passed.
        await aliceManager.StopAsync();
        var restarted = new VoiceE2eeManager(
            alice, hub.GetTransport(alice.UserId), new ManualClock(now.AddHours(-1)), store);
        hub.Rejoin(alice);
        await restarted.StartAsync(channelId, privateRoom: false);

        // Bob stays "ready" with the old epoch until the new envelope has
        // arrived, so wait for what matters: he can hear her again.
        long sequence = 10;
        await WaitUntilAsync(() =>
        {
            var number = sequence++;
            return restarted.EncryptFrame([1, 2, 3], number) is { } frame &&
                   bobManager.TryDecryptFrame(alice.UserId, number, frame, out _);
        });

        await restarted.StopAsync();
        await bobManager.StopAsync();
    }

    [Fact]
    public async Task A_Peer_The_Interface_Does_Not_Show_Gets_No_Key()
    {
        var channelId = Guid.NewGuid();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var mallory = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000003"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));
        Guid[] shown = [alice.UserId, bob.UserId];
        aliceManager.SetVisibleMembers(channelId, shown);
        bobManager.SetVisibleMembers(channelId, shown);
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);

        // The server lists a third peer for the key exchange, but the
        // participant list everyone looks at does not show her.
        hub.AddMember(mallory);
        var malloryManager = new VoiceE2eeManager(mallory, hub.GetTransport(mallory.UserId));
        await malloryManager.StartAsync(channelId, privateRoom: false);
        hub.Announce(mallory);
        await WaitUntilAsync(() => !aliceManager.IsReady && !bobManager.IsReady);

        Assert.Empty(hub.DeliveredTo(mallory.UserId));
        Assert.Contains(mallory.UserId.ToString("N")[..6], aliceManager.StatusText);
        // Nothing is sent rather than something she could read.
        Assert.Null(aliceManager.EncryptFrame([1], 1));

        // Once she is shown, the room agrees on a key that includes her.
        Guid[] all = [alice.UserId, bob.UserId, mallory.UserId];
        aliceManager.SetVisibleMembers(channelId, all);
        bobManager.SetVisibleMembers(channelId, all);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady && malloryManager.IsReady);

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
        await malloryManager.StopAsync();
    }

    [Fact]
    public async Task A_Key_From_A_Leader_Nobody_Sees_Is_Not_Adopted()
    {
        var channelId = Guid.NewGuid();
        // The lowest user id leads: the hidden peer would supply the key.
        var mallory = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000003"));
        var hub = new FakeVoiceHub(channelId, mallory, alice, bob);
        var malloryManager = new VoiceE2eeManager(mallory, hub.GetTransport(mallory.UserId));
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));
        Guid[] shown = [alice.UserId, bob.UserId];
        aliceManager.SetVisibleMembers(channelId, shown);
        bobManager.SetVisibleMembers(channelId, shown);

        await malloryManager.StartAsync(channelId, privateRoom: false);
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => malloryManager.IsReady && hub.DeliveredTo(bob.UserId).Count > 0);
        await Task.Delay(100);

        Assert.False(aliceManager.IsReady);
        Assert.False(bobManager.IsReady);

        await malloryManager.StopAsync();
        await aliceManager.StopAsync();
        await bobManager.StopAsync();
    }

    [Fact]
    public async Task The_First_Key_Exchange_After_Joining_Already_Leaves_Out_Whoever_Is_Not_Shown()
    {
        var channelId = Guid.NewGuid();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var mallory = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var hub = new FakeVoiceHub(channelId, alice, mallory);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var malloryManager = new VoiceE2eeManager(mallory, hub.GetTransport(mallory.UserId));

        // The interface reports before the voice connection starts. Reporting
        // only afterwards left the very first exchange of a session
        // unchecked: the key was out before anyone compared the lists.
        aliceManager.SetVisibleMembers(channelId, [alice.UserId]);
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await malloryManager.StartAsync(channelId, privateRoom: false);
        await Task.Delay(200);

        Assert.Empty(hub.DeliveredTo(mallory.UserId));
        Assert.False(aliceManager.IsReady);

        await aliceManager.StopAsync();
        await malloryManager.StopAsync();
    }

    [Fact]
    public async Task After_Devices_Were_Confirmed_The_Leader_Hands_Out_A_New_Key()
    {
        var channelId = Guid.NewGuid();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));
        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);
        var before = hub.DeliveredTo(bob.UserId);

        // A device that was left out while unconfirmed has no key, and its
        // owner may have stopped asking for one. Nothing about the roster
        // changes when the leader's user confirms it, so the leader has to
        // act on the confirmation itself.
        alice.RaiseDeviceKeysAccepted();

        await WaitUntilAsync(() => hub.DeliveredTo(bob.UserId).Count > before.Count);
        var after = hub.DeliveredTo(bob.UserId);
        Assert.DoesNotContain(after[^1].Envelope, before.Select(message => message.Envelope));
        long sequence = 1;
        await WaitUntilAsync(() =>
        {
            var number = sequence++;
            return aliceManager.EncryptFrame([1], number) is { } frame &&
                   bobManager.TryDecryptFrame(alice.UserId, number, frame, out _);
        });

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
    }

    [Fact]
    public async Task Until_The_Interface_Reports_For_This_Room_No_Key_Is_Shared()
    {
        var channelId = Guid.NewGuid();
        var alice = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var bob = new FakeVoiceCrypto(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var hub = new FakeVoiceHub(channelId, alice, bob);
        var aliceManager = new VoiceE2eeManager(alice, hub.GetTransport(alice.UserId));
        var bobManager = new VoiceE2eeManager(bob, hub.GetTransport(bob.UserId));
        // What the interface showed for the room Alice was in before.
        aliceManager.SetVisibleMembers(Guid.NewGuid(), [alice.UserId, bob.UserId]);

        await aliceManager.StartAsync(channelId, privateRoom: false);
        await bobManager.StartAsync(channelId, privateRoom: false);
        await Task.Delay(150);
        Assert.False(aliceManager.IsReady);
        Assert.Empty(hub.DeliveredTo(bob.UserId));

        aliceManager.SetVisibleMembers(channelId, [alice.UserId, bob.UserId]);
        await WaitUntilAsync(() => aliceManager.IsReady && bobManager.IsReady);

        await aliceManager.StopAsync();
        await bobManager.StopAsync();
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    internal static async Task WaitUntilAsync(Func<bool> condition)
    {
        // Generous: key exchange converges through background retries, and a
        // loaded CI runner (Windows, one busy core) can take well over 10 s.
        // Successful runs return as soon as the condition holds.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(45);
        while (!condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(condition(), "Voice key exchange did not finish in time.");
    }

    public sealed class FakeVoiceCrypto : IVoiceE2eeCrypto
    {
        private readonly E2eeKeyPair _encryption = E2eeCrypto.GenerateKeyPair();
        private readonly E2eeKeyPair _kem = HybridKem.GenerateKemKeyPair();
        private readonly E2eeKeyPair _signing = E2eeCrypto.GenerateSigningKeyPair();
        private readonly E2eeKeyPair _identity = AccountIdentityCrypto.Generate();

        public FakeVoiceCrypto(Guid userId)
        {
            UserId = userId;
            DeviceId = Guid.NewGuid();
        }

        public Guid UserId { get; }
        public Guid DeviceId { get; }
        public bool IsReady => true;
        public bool FailDeliveries { get; set; }

        /// <summary>Hands out keys without the requester's nonce, as when the server swallows the answers.</summary>
        public bool AnswersWithoutNonce { get; set; }

        /// <summary>
        /// Every epoch key this device wrapped for others, copied: the manager
        /// erases its own once the epoch is over.
        /// </summary>
        public ConcurrentDictionary<Guid, byte[]> HandedOut { get; } = new();

        public event Action? DeviceKeysAccepted;

        /// <summary>The user confirmed changed devices in the interface.</summary>
        public void RaiseDeviceKeysAccepted() => DeviceKeysAccepted?.Invoke();
        public Guid? LocalUserId => UserId;

        private volatile RoomMemberListResult? _roomMembers;
        private int _roomMemberChecks;

        /// <summary>The answer of the server and the checks behind it go missing (no network).</summary>
        public volatile bool RoomMembersUnreachable;

        /// <summary>How often this device asked for the members of a private room.</summary>
        public int RoomMemberChecks => Volatile.Read(ref _roomMemberChecks);

        /// <summary>Who the private room's list makes members, as this device would find it checked.</summary>
        public void SetRoomMembers(params FakeVoiceCrypto[] members) =>
            _roomMembers = new RoomMemberListResult(
                RoomMemberListState.Verified,
                members.Select(member => member.UserId).ToHashSet());

        /// <summary>The private room's list does not hold, for <paramref name="problem"/>.</summary>
        public void SetRoomMembersInvalid(string problem) =>
            _roomMembers = new RoomMemberListResult(RoomMemberListState.Invalid, new HashSet<Guid>(), problem);

        public Task<RoomMemberListResult> GetRoomMembersAsync(Guid channelId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _roomMemberChecks);
            return RoomMembersUnreachable
                ? Task.FromException<RoomMemberListResult>(new HttpRequestException("The server is not reachable."))
                : Task.FromResult(_roomMembers ?? throw new InvalidOperationException("No members set for the private room."));
        }

        public ChannelDeviceKeyDto Device => new(
            UserId,
            DeviceId,
            _encryption.PublicKey,
            _signing.PublicKey,
            _kem.PublicKey,
            _identity.PublicKey);

        public IReadOnlyList<VoiceKeyDeliveryDto> CreateVoiceKeyDeliveries(
            Guid channelId,
            Guid epoch,
            long createdAtUnixMs,
            string rosterHash,
            byte[] groupKey,
            IReadOnlyList<VoicePeerDto> peers,
            string? requestNonce = null)
        {
            if (FailDeliveries)
            {
                throw new InvalidOperationException("device key unusable");
            }

            HandedOut.TryAdd(epoch, (byte[])groupKey.Clone());
            var deliveries = new List<VoiceKeyDeliveryDto>();
            foreach (var peer in peers.Where(peer => peer.UserId != UserId))
            {
                foreach (var device in peer.Devices)
                {
                    deliveries.Add(new VoiceKeyDeliveryDto(
                        peer.UserId,
                        VoiceE2eeCrypto.WrapKey(
                            groupKey,
                            channelId,
                            epoch,
                            createdAtUnixMs,
                            rosterHash,
                            UserId,
                            DeviceId,
                            device.DeviceId,
                            new HybridRecipient(device.PublicKey, device.KemPublicKey),
                            _signing.PrivateKey,
                            AnswersWithoutNonce ? null : requestNonce)));
                }
            }

            return deliveries;
        }

        public VoiceKeyUnwrapResult? TryUnwrapVoiceKey(
            VoiceKeyReceivedDto message,
            IReadOnlyList<VoicePeerDto> peers)
        {
            var sender = peers.FirstOrDefault(peer => peer.UserId == message.FromUserId);
            if (sender is null)
            {
                return null;
            }

            foreach (var device in sender.Devices)
            {
                var result = VoiceE2eeCrypto.TryUnwrapKey(
                    message.Envelope,
                    message.ChannelId,
                    message.FromUserId,
                    device.DeviceId,
                    device.SigningPublicKey,
                    DeviceId,
                    new HybridKeys(_encryption.PrivateKey, _kem.PrivateKey));
                if (result is not null)
                {
                    return result;
                }
            }

            return null;
        }
    }

    public sealed class FakeVoiceHub
    {
        private readonly object _gate = new();
        private readonly Guid _channelId;
        private readonly Dictionary<Guid, FakeVoiceCrypto> _members = [];
        private readonly Dictionary<Guid, FakeTransport> _transports = [];

        // As on the server: a new voice session for every join.
        private readonly Dictionary<Guid, Guid> _sessions = [];

        // As on the server: every member's number in the room, the smallest
        // free one from 1, by which the relay names a speaker.
        private readonly Dictionary<Guid, int> _indexes = [];
        private readonly HashSet<Guid> _withoutDevice = [];
        private readonly List<(Guid Target, VoiceKeyReceivedDto Message)> _delivered = [];

        /// <summary>Key requests are lost on the way while set.</summary>
        public volatile bool DropRequests;

        /// <summary>Key deliveries are refused (e.g. rate limited) while set.</summary>
        public volatile bool FailSends;

        public FakeVoiceHub(Guid channelId, params FakeVoiceCrypto[] members)
        {
            _channelId = channelId;
            foreach (var member in members)
            {
                _members[member.UserId] = member;
                _sessions[member.UserId] = Guid.NewGuid();
                _indexes[member.UserId] = FreeIndexLocked();
                _transports[member.UserId] = new FakeTransport(this, member);
            }
        }

        /// <summary>The member's number in the room (<see cref="VoicePeerDto.Index"/>).</summary>
        public int IndexOf(Guid userId)
        {
            lock (_gate)
            {
                return _indexes[userId];
            }
        }

        private int FreeIndexLocked()
        {
            var index = 1;
            while (_indexes.ContainsValue(index))
            {
                index++;
            }

            return index;
        }

        public FakeTransport GetTransport(Guid userId)
        {
            lock (_gate)
            {
                return _transports[userId];
            }
        }

        public void AddMember(FakeVoiceCrypto member)
        {
            lock (_gate)
            {
                _members[member.UserId] = member;
                _sessions[member.UserId] = Guid.NewGuid();
                _indexes.Remove(member.UserId);
                _indexes[member.UserId] = FreeIndexLocked();
                _transports[member.UserId] = new FakeTransport(this, member);
            }
        }

        /// <summary>The member leaves; with <paramref name="notify"/> everyone left is told.</summary>
        public void RemoveMember(FakeVoiceCrypto member, bool notify = true)
        {
            FakeTransport[] remaining;
            lock (_gate)
            {
                _members.Remove(member.UserId);
                _indexes.Remove(member.UserId);
                _transports.Remove(member.UserId);
                remaining = _transports.Values.ToArray();
            }

            if (notify)
            {
                foreach (var transport in remaining)
                {
                    transport.RaisePresenceChanged(Presence(member, inChannel: false));
                }
            }
        }

        public void Announce(FakeVoiceCrypto member)
        {
            FakeTransport[] transports;
            lock (_gate)
            {
                transports = _transports.Values.ToArray();
            }

            foreach (var transport in transports)
            {
                transport.RaisePresenceChanged(Presence(member, inChannel: true));
            }
        }

        /// <summary>The member joins again: a new voice session, announced to everyone.</summary>
        public void Rejoin(FakeVoiceCrypto member)
        {
            lock (_gate)
            {
                _sessions[member.UserId] = Guid.NewGuid();
                // The new session replaces the old one, whose number is free again.
                _indexes.Remove(member.UserId);
                _indexes[member.UserId] = FreeIndexLocked();
            }

            Announce(member);
        }

        /// <summary>Tells only <paramref name="recipient"/> about the member.</summary>
        public void Notify(Guid recipient, FakeVoiceCrypto member, bool inChannel) =>
            GetTransport(recipient).RaisePresenceChanged(Presence(member, inChannel));

        public IReadOnlyList<VoiceKeyReceivedDto> DeliveredTo(Guid userId)
        {
            lock (_gate)
            {
                return _delivered
                    .Where(item => item.Target == userId)
                    .Select(item => item.Message)
                    .ToArray();
            }
        }

        private PresenceUserDto Presence(FakeVoiceCrypto member, bool inChannel) => new(
            member.UserId,
            member.UserId.ToString("N")[..6],
            member.UserId.ToString("N")[..6],
            "member",
            "#F2A65A",
            string.Empty,
            inChannel ? _channelId : null,
            false,
            false,
            false,
            DateTimeOffset.UtcNow);

        /// <summary>The server lists the member without any device (no key can reach it).</summary>
        public void SetWithoutDevice(Guid userId)
        {
            lock (_gate)
            {
                _withoutDevice.Add(userId);
            }
        }

        public VoicePeerDto[] Peers()
        {
            lock (_gate)
            {
                return _members.Values
                    .Select(member => new VoicePeerDto(
                        member.UserId,
                        member.UserId.ToString("N")[..6],
                        _withoutDevice.Contains(member.UserId) ? [] : [member.Device],
                        _sessions[member.UserId],
                        _indexes[member.UserId]))
                    .ToArray();
            }
        }

        public Task SendAsync(Guid senderId, Guid channelId, IReadOnlyList<VoiceKeyDeliveryDto> deliveries)
        {
            if (FailSends)
            {
                return Task.FromException(new InvalidOperationException("rate_limited"));
            }

            foreach (var delivery in deliveries)
            {
                FakeTransport? target;
                var message = new VoiceKeyReceivedDto(channelId, senderId, delivery.Envelope);
                lock (_gate)
                {
                    if (!_transports.TryGetValue(delivery.TargetUserId, out target))
                    {
                        continue;
                    }

                    _delivered.Add((delivery.TargetUserId, message));
                }

                target.RaiseKeyReceived(message);
            }

            return Task.CompletedTask;
        }

        /// <summary>Key requests that reached the room.</summary>
        public int Requests => Volatile.Read(ref _requests);

        private int _requests;

        public Task RequestAsync(Guid senderId, Guid channelId, string nonce)
        {
            if (DropRequests)
            {
                return Task.CompletedTask;
            }

            Interlocked.Increment(ref _requests);

            FakeTransport[] others;
            lock (_gate)
            {
                others = _transports.Values.Where(transport => transport.UserId != senderId).ToArray();
            }

            foreach (var transport in others)
            {
                transport.RaiseKeyRequested(new VoiceKeyRequestedDto(channelId, senderId, nonce));
            }

            return Task.CompletedTask;
        }

        public sealed class FakeTransport : IVoiceKeyTransport
        {
#pragma warning disable CS0067
            private readonly FakeVoiceHub _hub;
            private readonly FakeVoiceCrypto _crypto;

            public FakeTransport(FakeVoiceHub hub, FakeVoiceCrypto crypto)
            {
                _hub = hub;
                _crypto = crypto;
            }

            public Guid UserId => _crypto.UserId;

            public event Action<PresenceSnapshotDto>? PresenceSnapshotReceived;
            public event Action<PresenceUserDto>? PresenceChanged;
            public event Action<Guid>? PresenceRemoved;
            public event Action<VoiceKeyReceivedDto>? VoiceKeyReceived;
            public event Action<VoiceKeyRequestedDto>? VoiceKeyRequested;
            public event Action? Reconnected;
#pragma warning restore CS0067

            public Task<VoicePeerDto[]> GetVoicePeersAsync(
                Guid channelId,
                CancellationToken cancellationToken = default) =>
                Task.FromResult(_hub.Peers());

            public Task SendVoiceKeysAsync(
                Guid channelId,
                IReadOnlyList<VoiceKeyDeliveryDto> deliveries,
                CancellationToken cancellationToken = default) =>
                _hub.SendAsync(UserId, channelId, deliveries);

            public Task RequestVoiceKeyAsync(
                Guid channelId,
                string nonce,
                CancellationToken cancellationToken = default) =>
                _hub.RequestAsync(UserId, channelId, nonce);

            public void RaiseKeyReceived(VoiceKeyReceivedDto message) => VoiceKeyReceived?.Invoke(message);
            public void RaiseKeyRequested(VoiceKeyRequestedDto message) => VoiceKeyRequested?.Invoke(message);
            public void RaisePresenceChanged(PresenceUserDto message) => PresenceChanged?.Invoke(message);
        }
    }
}

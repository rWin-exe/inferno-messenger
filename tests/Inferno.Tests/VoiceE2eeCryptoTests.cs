using System.Buffers.Binary;
using System.Security.Cryptography;
using Inferno.Shared.Crypto;
using Inferno.Shared.Voice;
using Xunit;

namespace Inferno.Tests;

public sealed class VoiceE2eeCryptoTests
{
    /// <summary>A device's receiving keys, ECDH and ML-KEM.</summary>
    internal sealed record HybridDevice(E2eeKeyPair Ecdh, E2eeKeyPair Kem)
    {
        public string PublicKey => Ecdh.PublicKey;

        public HybridRecipient Recipient => new(Ecdh.PublicKey, Kem.PublicKey);

        public HybridKeys Keys => new(Ecdh.PrivateKey, Kem.PrivateKey);

        public static HybridDevice Create() => new(E2eeCrypto.GenerateKeyPair(), HybridKem.GenerateKemKeyPair());
    }

    [Fact]
    public void VoiceKey_CanBeWrappedForOneDevice_AndUnwrapped()
    {
        var sender = E2eeCrypto.GenerateKeyPair();
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        var recipient = HybridDevice.Create();
        var channelId = Guid.NewGuid();
        var epoch = Guid.NewGuid();
        var senderUserId = Guid.NewGuid();
        var senderDeviceId = Guid.NewGuid();
        var recipientDeviceId = Guid.NewGuid();
        var roster = VoiceE2eeCrypto.ComputeRosterHash([
            new VoiceRosterEntry(senderUserId, senderDeviceId, sender.PublicKey),
            new VoiceRosterEntry(Guid.NewGuid(), recipientDeviceId, recipient.PublicKey)
        ]);
        var groupKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

        var envelope = VoiceE2eeCrypto.WrapKey(
            groupKey,
            channelId,
            epoch,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            roster,
            senderUserId,
            senderDeviceId,
            recipientDeviceId,
            recipient.Recipient,
            signing.PrivateKey);

        var unwrapped = VoiceE2eeCrypto.TryUnwrapKey(
            envelope,
            channelId,
            senderUserId,
            senderDeviceId,
            signing.PublicKey,
            recipientDeviceId,
            recipient.Keys);

        Assert.NotNull(unwrapped);
        Assert.Equal(epoch, unwrapped.Epoch);
        Assert.Equal(roster, unwrapped.RosterHash);
        Assert.Equal(groupKey, unwrapped.Key);
    }

    [Fact]
    public void VoiceKey_RejectsWrongRecipientOrTampering()
    {
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        var recipient = HybridDevice.Create();
        var other = E2eeCrypto.GenerateKeyPair();
        var channelId = Guid.NewGuid();
        var epoch = Guid.NewGuid();
        var senderUserId = Guid.NewGuid();
        var senderDeviceId = Guid.NewGuid();
        var recipientDeviceId = Guid.NewGuid();
        var roster = VoiceE2eeCrypto.ComputeRosterHash([
            new VoiceRosterEntry(senderUserId, senderDeviceId, other.PublicKey)
        ]);
        var envelope = VoiceE2eeCrypto.WrapKey(
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(32),
            channelId,
            epoch,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            roster,
            senderUserId,
            senderDeviceId,
            recipientDeviceId,
            recipient.Recipient,
            signing.PrivateKey);

        Assert.Null(VoiceE2eeCrypto.TryUnwrapKey(
            envelope,
            channelId,
            senderUserId,
            senderDeviceId,
            signing.PublicKey,
            Guid.NewGuid(),
            recipient.Keys));

        var tampered = envelope.Replace("\"epoch\":\"", "\"epoch\":\"0", StringComparison.Ordinal);
        Assert.Null(VoiceE2eeCrypto.TryUnwrapKey(
            tampered,
            channelId,
            senderUserId,
            senderDeviceId,
            signing.PublicKey,
            recipientDeviceId,
            recipient.Keys));
    }

    [Fact]
    public void A_Request_Nonce_Is_Signed_Into_The_Envelope()
    {
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        var recipient = HybridDevice.Create();
        var channelId = Guid.NewGuid();
        var senderUserId = Guid.NewGuid();
        var senderDeviceId = Guid.NewGuid();
        var recipientDeviceId = Guid.NewGuid();
        var roster = VoiceE2eeCrypto.ComputeRosterHash([
            new VoiceRosterEntry(Guid.NewGuid(), recipientDeviceId, recipient.PublicKey)
        ]);
        string Wrap(string? nonce) => VoiceE2eeCrypto.WrapKey(
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(32),
            channelId,
            Guid.NewGuid(),
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            roster,
            senderUserId,
            senderDeviceId,
            recipientDeviceId,
            recipient.Recipient,
            signing.PrivateKey,
            nonce);
        VoiceKeyUnwrapResult? Unwrap(string envelope) => VoiceE2eeCrypto.TryUnwrapKey(
            envelope,
            channelId,
            senderUserId,
            senderDeviceId,
            signing.PublicKey,
            recipientDeviceId,
            recipient.Keys);

        var nonce = VoiceE2eeCrypto.NewRequestNonce();
        Assert.True(VoiceE2eeCrypto.IsValidRequestNonce(nonce));
        var answered = Wrap(nonce);
        Assert.Equal(nonce, Unwrap(answered)?.RequestNonce);

        // A server cannot attach a nonce to an envelope the leader made
        // without one, nor swap the nonce of an answer.
        var unsolicited = Wrap(null);
        Assert.DoesNotContain("requestNonce", unsolicited, StringComparison.Ordinal);
        Assert.Null(Unwrap(unsolicited)!.RequestNonce);
        var other = VoiceE2eeCrypto.NewRequestNonce();
        Assert.Null(Unwrap(unsolicited.Replace("}", $",\"requestNonce\":\"{other}\"}}", StringComparison.Ordinal)));
        Assert.Null(Unwrap(answered.Replace(nonce, other, StringComparison.Ordinal)));

        Assert.Throws<E2eeException>(() => Wrap("not-a-nonce"));
        Assert.False(VoiceE2eeCrypto.IsValidRequestNonce(nonce.ToUpperInvariant()));
        Assert.False(VoiceE2eeCrypto.IsValidRequestNonce(nonce[..30]));
    }

    [Fact]
    public void VoiceFrame_RoundTrips_AndBindsSenderSequenceAndEpoch()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var channelId = Guid.NewGuid();
        var epoch = Guid.NewGuid();
        var senderId = Guid.NewGuid();
        var opus = new byte[] { 0xF8, 0xFF, 0xFE, 1, 2, 3, 4, 5 };
        using var cipher = VoiceE2eeCrypto.CreateFrameCipher(key, channelId, epoch, senderId);
        var frame = VoiceE2eeCrypto.EncryptFrame(cipher, channelId, epoch, senderId, 42, opus);
        var plaintext = new byte[VoiceE2eeCrypto.MaxFrameOpusSize];

        // Epoch tag, ciphertext and GCM tag: the nonce is the sequence and
        // does not travel with the frame.
        Assert.Equal(18, VoiceE2eeCrypto.FrameOverhead);
        Assert.Equal(opus.Length + VoiceE2eeCrypto.FrameOverhead, frame.Length);
        Assert.True(VoiceE2eeCrypto.TryReadEpochTag(frame, out var tag));
        Assert.Equal(VoiceE2eeCrypto.EpochTag(epoch), tag);
        Assert.True(VoiceE2eeCrypto.TryDecryptFrame(
            frame,
            cipher,
            channelId,
            epoch,
            senderId,
            42,
            plaintext,
            out var length));
        Assert.Equal(opus, plaintext.AsSpan(0, length).ToArray());

        Assert.False(VoiceE2eeCrypto.TryDecryptFrame(
            frame,
            cipher,
            channelId,
            epoch,
            senderId,
            43,
            plaintext,
            out _));
        Assert.False(VoiceE2eeCrypto.TryDecryptFrame(
            frame,
            cipher,
            channelId,
            Guid.NewGuid(),
            senderId,
            42,
            plaintext,
            out _));

        // A changed byte of ciphertext or GCM tag does not open. (The epoch
        // tag only picks the key to try; the epoch itself is authenticated.)
        for (var index = VoiceE2eeCrypto.FrameEpochTagSize; index < frame.Length; index++)
        {
            var changed = (byte[])frame.Clone();
            changed[index] ^= 0x01;
            Assert.False(
                VoiceE2eeCrypto.TryDecryptFrame(changed, cipher, channelId, epoch, senderId, 42, plaintext, out _),
                $"Byte {index}.");
        }
    }

    [Fact]
    public void A_Frame_Opens_Only_With_The_Senders_Own_Frame_Cipher()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var channel = Guid.NewGuid();
        var epoch = Guid.NewGuid();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        using var aliceCipher = VoiceE2eeCrypto.CreateFrameCipher(key, channel, epoch, alice);
        var frame = VoiceE2eeCrypto.EncryptFrame(aliceCipher, channel, epoch, alice, 7, [1, 2, 3, 4]);

        Assert.True(Opens(frame, key, channel, epoch, alice, 7));

        // The frame key of another sender in the same epoch, of another epoch
        // or room, or of another epoch key.
        Assert.False(Opens(frame, key, channel, epoch, bob, 7));
        Assert.False(Opens(frame, key, channel, Guid.NewGuid(), alice, 7));
        Assert.False(Opens(frame, key, Guid.NewGuid(), epoch, alice, 7));
        Assert.False(Opens(frame, RandomNumberGenerator.GetBytes(32), channel, epoch, alice, 7));

        // Alice's own frame key, but another sequence, or the frame passed
        // off as another sender's, epoch's or room's.
        var plaintext = new byte[VoiceE2eeCrypto.MaxFrameOpusSize];
        Assert.False(VoiceE2eeCrypto.TryDecryptFrame(frame, aliceCipher, channel, epoch, alice, 8, plaintext, out _));
        Assert.False(VoiceE2eeCrypto.TryDecryptFrame(frame, aliceCipher, channel, epoch, bob, 7, plaintext, out _));
        Assert.False(VoiceE2eeCrypto.TryDecryptFrame(frame, aliceCipher, channel, Guid.NewGuid(), alice, 7, plaintext, out _));
        Assert.False(VoiceE2eeCrypto.TryDecryptFrame(frame, aliceCipher, Guid.NewGuid(), epoch, alice, 7, plaintext, out _));
    }

    [Fact]
    public void Two_Senders_With_The_Same_Sequence_Produce_Different_Ciphertexts()
    {
        // The nonce is the sequence, and every sender counts on its own: only
        // the key per sender keeps two frames with the same number from
        // sharing a keystream (which would reveal both).
        var key = RandomNumberGenerator.GetBytes(32);
        var channel = Guid.NewGuid();
        var epoch = Guid.NewGuid();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        byte[] opus = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
        using var aliceCipher = VoiceE2eeCrypto.CreateFrameCipher(key, channel, epoch, alice);
        using var bobCipher = VoiceE2eeCrypto.CreateFrameCipher(key, channel, epoch, bob);

        var fromAlice = VoiceE2eeCrypto.EncryptFrame(aliceCipher, channel, epoch, alice, 1_000, opus);
        var fromBob = VoiceE2eeCrypto.EncryptFrame(bobCipher, channel, epoch, bob, 1_000, opus);

        Assert.Equal(fromAlice[..VoiceE2eeCrypto.FrameEpochTagSize], fromBob[..VoiceE2eeCrypto.FrameEpochTagSize]);
        var aliceCiphertext = fromAlice[VoiceE2eeCrypto.FrameEpochTagSize..^VoiceE2eeCrypto.FrameTagSize];
        var bobCiphertext = fromBob[VoiceE2eeCrypto.FrameEpochTagSize..^VoiceE2eeCrypto.FrameTagSize];
        Assert.NotEqual(aliceCiphertext, bobCiphertext);
        Assert.NotEqual(fromAlice[^VoiceE2eeCrypto.FrameTagSize..], fromBob[^VoiceE2eeCrypto.FrameTagSize..]);
    }

    [Fact]
    public void The_Epoch_Tag_Is_Stable_For_One_Epoch()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var channel = Guid.NewGuid();
        var epoch = Guid.NewGuid();
        var tag = VoiceE2eeCrypto.EpochTag(epoch);
        Assert.Equal(tag, VoiceE2eeCrypto.EpochTag(Guid.Parse(epoch.ToString())));

        // Every frame of the epoch carries it, whoever sends it and whatever
        // its number, in the first two bytes (big endian).
        foreach (var sender in new[] { Guid.NewGuid(), Guid.NewGuid() })
        {
            using var cipher = VoiceE2eeCrypto.CreateFrameCipher(key, channel, epoch, sender);
            foreach (var sequence in new[] { 0, 1, VoiceProtocol.MaxSequence })
            {
                var frame = VoiceE2eeCrypto.EncryptFrame(cipher, channel, epoch, sender, sequence, [9, 9, 9]);
                Assert.True(VoiceE2eeCrypto.TryReadEpochTag(frame, out var read));
                Assert.Equal(tag, read);
                Assert.Equal(tag, BinaryPrimitives.ReadUInt16BigEndian(frame));
            }
        }

        // Other epochs have their own (these two fixed ones differ).
        Assert.NotEqual(
            VoiceE2eeCrypto.EpochTag(Guid.Parse("00000000-0000-0000-0000-000000000001")),
            VoiceE2eeCrypto.EpochTag(Guid.Parse("00000000-0000-0000-0000-000000000002")));

        // Too short to be a frame: tag, at least one byte of Opus, GCM tag.
        Assert.False(VoiceE2eeCrypto.TryReadEpochTag(new byte[VoiceE2eeCrypto.FrameOverhead], out _));
    }

    [Fact]
    public void A_Frame_Fits_The_Largest_Payload_And_Its_Number_The_48_Bits_Of_The_Transport()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var channel = Guid.NewGuid();
        var epoch = Guid.NewGuid();
        var sender = Guid.NewGuid();
        using var cipher = VoiceE2eeCrypto.CreateFrameCipher(key, channel, epoch, sender);
        byte[] Encrypt(long sequence, int length) =>
            VoiceE2eeCrypto.EncryptFrame(cipher, channel, epoch, sender, sequence, new byte[length]);

        // The largest Opus frame fills the largest payload a datagram carries.
        Assert.Equal(VoiceProtocol.MaxAudioPayloadSize, Encrypt(1, VoiceE2eeCrypto.MaxFrameOpusSize).Length);
        Assert.Throws<E2eeException>(() => Encrypt(1, VoiceE2eeCrypto.MaxFrameOpusSize + 1));
        Assert.Throws<E2eeException>(() => Encrypt(1, 0));

        // The nonce is the number the transport carries: 48 bits, no more.
        var last = Encrypt(VoiceProtocol.MaxSequence, 3);
        var plaintext = new byte[VoiceE2eeCrypto.MaxFrameOpusSize];
        Assert.True(VoiceE2eeCrypto.TryDecryptFrame(last, cipher, channel, epoch, sender, VoiceProtocol.MaxSequence, plaintext, out _));
        Assert.Throws<E2eeException>(() => Encrypt(VoiceProtocol.MaxSequence + 1, 3));
        Assert.Throws<E2eeException>(() => Encrypt(-1, 3));
        Assert.False(VoiceE2eeCrypto.TryDecryptFrame(last, cipher, channel, epoch, sender, -1, plaintext, out _));

        Assert.Throws<E2eeException>(() => VoiceE2eeCrypto.CreateFrameCipher(key.AsSpan(0, 16), channel, epoch, sender));
    }

    private static bool Opens(byte[] frame, byte[] epochKey, Guid channel, Guid epoch, Guid sender, long sequence)
    {
        using var cipher = VoiceE2eeCrypto.CreateFrameCipher(epochKey, channel, epoch, sender);
        var plaintext = new byte[VoiceE2eeCrypto.MaxFrameOpusSize];
        return VoiceE2eeCrypto.TryDecryptFrame(frame, cipher, channel, epoch, sender, sequence, plaintext, out _);
    }

    [Fact]
    public void RosterHash_IsIndependentOfInputOrder_AndChangesWithKeys()
    {
        var userA = Guid.NewGuid();
        var deviceA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var deviceB = Guid.NewGuid();
        var keyA = E2eeCrypto.GenerateKeyPair().PublicKey;
        var keyB = E2eeCrypto.GenerateKeyPair().PublicKey;
        var one = VoiceE2eeCrypto.ComputeRosterHash([
            new VoiceRosterEntry(userA, deviceA, keyA),
            new VoiceRosterEntry(userB, deviceB, keyB)
        ]);
        var two = VoiceE2eeCrypto.ComputeRosterHash([
            new VoiceRosterEntry(userB, deviceB, keyB),
            new VoiceRosterEntry(userA, deviceA, keyA)
        ]);
        var changed = VoiceE2eeCrypto.ComputeRosterHash([
            new VoiceRosterEntry(userA, deviceA, keyB),
            new VoiceRosterEntry(userB, deviceB, keyA)
        ]);

        Assert.Equal(one, two);
        Assert.NotEqual(one, changed);
        Assert.Equal(64, one.Length);
    }
}

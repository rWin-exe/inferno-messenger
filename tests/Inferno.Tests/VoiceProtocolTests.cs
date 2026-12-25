using System.Security.Cryptography;
using Inferno.Shared.Crypto;
using Inferno.Shared.Voice;
using Xunit;

namespace Inferno.Tests;

public sealed class VoiceProtocolTests
{
    private static readonly VoicePacketType[] ClientTypes =
        [VoicePacketType.Hello, VoicePacketType.Audio, VoicePacketType.KeepAlive, VoicePacketType.Goodbye];

    private static readonly VoicePacketType[] RelayTypes = [VoicePacketType.Audio, VoicePacketType.Pong];

    private static byte[] CreateKey() => RandomNumberGenerator.GetBytes(VoiceProtocol.KeySize);

    [Fact]
    public void Client_packets_round_trip_for_every_type_a_client_sends()
    {
        var (clientToRelay, _) = VoiceProtocol.DeriveKeys(CreateKey());

        foreach (var type in ClientTypes)
        {
            var payload = RandomNumberGenerator.GetBytes(48);
            var datagram = VoiceProtocol.SealClientPacket(type, 0xDEADBEEF, 42, payload, clientToRelay);

            Assert.Equal(VoiceProtocol.ClientPacketLength(payload.Length), datagram.Length);
            // What the relay reads before it looks the session up.
            Assert.True(VoiceProtocol.TryReadClientHeader(datagram, out var unverified));
            Assert.Equal(new VoiceClientHeader(type, 0xDEADBEEF, 42), unverified);
            Assert.True(VoiceProtocol.TryOpenClientPacket(datagram, clientToRelay, out var header, out var opened));
            Assert.Equal(new VoiceClientHeader(type, 0xDEADBEEF, 42), header);
            Assert.Equal(payload, opened.ToArray());
        }

        // A Pong comes from the relay only.
        Assert.Throws<ArgumentException>(() =>
            VoiceProtocol.SealClientPacket(VoicePacketType.Pong, 1, 1, [], clientToRelay));
    }

    [Fact]
    public void Relay_packets_round_trip_with_speaker_sequence_and_control_count()
    {
        var (_, relayToClient) = VoiceProtocol.DeriveKeys(CreateKey());

        foreach (var type in RelayTypes)
        {
            var payload = RandomNumberGenerator.GetBytes(48);
            var datagram = VoiceProtocol.SealRelayPacket(type, 0xA5, 0x1234, 42, payload, relayToClient);

            Assert.Equal(VoiceProtocol.RelayPacketLength(payload.Length), datagram.Length);
            Assert.True(VoiceProtocol.TryOpenRelayPacket(datagram, relayToClient, out var header, out var opened));
            Assert.Equal(new VoiceRelayHeader(type, 0xA5, 0x1234, 42), header);
            Assert.Equal(payload, opened.ToArray());
        }

        // The relay sends audio and Pongs only.
        Assert.Throws<ArgumentException>(() =>
            VoiceProtocol.SealRelayPacket(VoicePacketType.KeepAlive, 0, 0, 1, [], relayToClient));
    }

    [Fact]
    public void The_wire_layout_is_the_documented_one()
    {
        var key = CreateKey();

        // Version 2 and type · session · sequence (48 bits), big endian · payload · MAC.
        var uplink = VoiceProtocol.SealClientPacket(VoicePacketType.Audio, 0x0A0B0C0D, 0x0102_0304_0506, [0xEE], key);
        Assert.Equal([0x22, 0x0A, 0x0B, 0x0C, 0x0D, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0xEE], uplink[..^VoiceProtocol.MacSize]);

        // Version 2 and type · control count · speaker · sequence · payload · MAC.
        var downlink = VoiceProtocol.SealRelayPacket(VoicePacketType.Pong, 0x7F, 0x0A0B, 0x0102_0304_0506, [0xEE], key);
        Assert.Equal([0x25, 0x7F, 0x0A, 0x0B, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0xEE], downlink[..^VoiceProtocol.MacSize]);

        // The MAC: HMAC-SHA-256 over everything before it, cut to 8 bytes.
        Assert.Equal(HMACSHA256.HashData(key, uplink[..^VoiceProtocol.MacSize])[..VoiceProtocol.MacSize], uplink[^VoiceProtocol.MacSize..]);
        Assert.Equal(HMACSHA256.HashData(key, downlink[..^VoiceProtocol.MacSize])[..VoiceProtocol.MacSize], downlink[^VoiceProtocol.MacSize..]);
    }

    [Fact]
    public void An_empty_payload_round_trips()
    {
        var (clientToRelay, relayToClient) = VoiceProtocol.DeriveKeys(CreateKey());

        // Nothing is encrypted at this layer, so an empty payload needs no
        // stand-in byte (Android's AES-GCM refused an empty plaintext).
        var goodbye = VoiceProtocol.SealClientPacket(VoicePacketType.Goodbye, 7, 1, [], clientToRelay);
        Assert.Equal(VoiceProtocol.ClientHeaderSize + VoiceProtocol.MacSize, goodbye.Length);
        Assert.True(VoiceProtocol.TryOpenClientPacket(goodbye, clientToRelay, out var header, out var payload));
        Assert.Equal(VoicePacketType.Goodbye, header.Type);
        Assert.True(payload.IsEmpty);

        var pong = VoiceProtocol.SealRelayPacket(VoicePacketType.Pong, 0, 0, 1, [], relayToClient);
        Assert.True(VoiceProtocol.TryOpenRelayPacket(pong, relayToClient, out var pongHeader, out var pongPayload));
        Assert.Equal(VoicePacketType.Pong, pongHeader.Type);
        Assert.True(pongPayload.IsEmpty);
    }

    [Fact]
    public void A_flipped_bit_anywhere_in_header_payload_or_mac_fails()
    {
        var (clientToRelay, relayToClient) = VoiceProtocol.DeriveKeys(CreateKey());
        var uplink = VoiceProtocol.SealClientPacket(
            VoicePacketType.Audio, 0x01020304, 1234, RandomNumberGenerator.GetBytes(20), clientToRelay);
        var downlink = VoiceProtocol.SealRelayPacket(
            VoicePacketType.Audio, 3, 2, 1234, RandomNumberGenerator.GetBytes(20), relayToClient);

        for (var bit = 0; bit < uplink.Length * 8; bit++)
        {
            var changed = (byte[])uplink.Clone();
            changed[bit / 8] ^= (byte)(1 << (bit % 8));
            Assert.False(VoiceProtocol.TryOpenClientPacket(changed, clientToRelay, out _, out _), $"Client packet, bit {bit}.");
        }

        for (var bit = 0; bit < downlink.Length * 8; bit++)
        {
            var changed = (byte[])downlink.Clone();
            changed[bit / 8] ^= (byte)(1 << (bit % 8));
            Assert.False(VoiceProtocol.TryOpenRelayPacket(changed, relayToClient, out _, out _), $"Relay packet, bit {bit}.");
        }

        // Cut short or extended by a byte.
        Assert.False(VoiceProtocol.TryOpenClientPacket(uplink[..^1], clientToRelay, out _, out _));
        Assert.False(VoiceProtocol.TryOpenClientPacket([.. uplink, 0], clientToRelay, out _, out _));
        Assert.False(VoiceProtocol.TryOpenRelayPacket(downlink[..^1], relayToClient, out _, out _));
        Assert.False(VoiceProtocol.TryOpenRelayPacket([.. downlink, 0], relayToClient, out _, out _));

        // Unchanged, both open: the failures above are the flipped bits'.
        Assert.True(VoiceProtocol.TryOpenClientPacket(uplink, clientToRelay, out _, out _));
        Assert.True(VoiceProtocol.TryOpenRelayPacket(downlink, relayToClient, out _, out _));
    }

    [Fact]
    public void A_packet_of_one_direction_does_not_open_as_one_of_the_other()
    {
        // Client and relay hold the same session key. The keys of the two
        // directions are derived from it, the same on both sides, and differ.
        var sessionKey = CreateKey();
        var (clientToRelay, relayToClient) = VoiceProtocol.DeriveKeys(sessionKey);
        Assert.NotEqual(clientToRelay, relayToClient);
        Assert.NotEqual(sessionKey, clientToRelay);
        Assert.NotEqual(sessionKey, relayToClient);
        var again = VoiceProtocol.DeriveKeys(sessionKey);
        Assert.Equal(clientToRelay, again.ClientToRelay);
        Assert.Equal(relayToClient, again.RelayToClient);

        // Both layouts read as audio of the other direction (the type byte is
        // the same), so only the key tells them apart: the relay's packet
        // sent back to the relay, and the client's own reflected to it.
        var payload = RandomNumberGenerator.GetBytes(30);
        var uplink = VoiceProtocol.SealClientPacket(VoicePacketType.Audio, 0x00010203, 7, payload, clientToRelay);
        var downlink = VoiceProtocol.SealRelayPacket(VoicePacketType.Audio, 0, 1, 7, payload, relayToClient);

        Assert.False(VoiceProtocol.TryOpenClientPacket(downlink, clientToRelay, out _, out _));
        Assert.False(VoiceProtocol.TryOpenRelayPacket(uplink, relayToClient, out _, out _));
    }

    [Fact]
    public void A_wrong_session_key_fails()
    {
        var mine = VoiceProtocol.DeriveKeys(CreateKey());
        var other = VoiceProtocol.DeriveKeys(CreateKey());
        var payload = RandomNumberGenerator.GetBytes(20);
        var uplink = VoiceProtocol.SealClientPacket(VoicePacketType.Audio, 5, 1, payload, mine.ClientToRelay);
        var downlink = VoiceProtocol.SealRelayPacket(VoicePacketType.Audio, 0, 1, 1, payload, mine.RelayToClient);

        Assert.False(VoiceProtocol.TryOpenClientPacket(uplink, other.ClientToRelay, out _, out _));
        Assert.False(VoiceProtocol.TryOpenRelayPacket(downlink, other.RelayToClient, out _, out _));

        // Without a key nothing opens, not even what was sealed without one.
        var keyless = VoiceProtocol.SealClientPacket(VoicePacketType.Audio, 5, 1, payload, []);
        Assert.False(VoiceProtocol.TryOpenClientPacket(keyless, [], out _, out _));
        Assert.False(VoiceProtocol.TryOpenClientPacket(uplink, mine.ClientToRelay.AsSpan(0, 16), out _, out _));
    }

    [Fact]
    public void A_sequence_outside_48_bits_throws_when_sealing()
    {
        var key = CreateKey();
        var buffer = new byte[VoiceProtocol.MaxDatagramSize];

        foreach (var sequence in new[] { -1, long.MinValue, VoiceProtocol.MaxSequence + 1, long.MaxValue })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                VoiceProtocol.SealClientPacket(VoicePacketType.Audio, 1, sequence, [1], key));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                VoiceProtocol.SealClientPacket(buffer, VoicePacketType.Audio, 1, sequence, [1], key));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                VoiceProtocol.SealRelayPacket(VoicePacketType.Audio, 0, 1, sequence, [1], key));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                VoiceProtocol.SealRelayPacket(buffer, VoicePacketType.Audio, 0, 1, sequence, [1], key));
        }
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(0xFFFF_FFFFL)]
    [InlineData(0x1_0000_0000L)]
    [InlineData(0x7FFF_FFFF_FFFFL)]
    [InlineData(0x8000_0000_0000L)]
    [InlineData(VoiceProtocol.MaxSequence - 1)]
    [InlineData(VoiceProtocol.MaxSequence)]
    public void Sequences_up_to_the_48_bit_limit_round_trip(long sequence)
    {
        var (clientToRelay, relayToClient) = VoiceProtocol.DeriveKeys(CreateKey());

        var uplink = VoiceProtocol.SealClientPacket(VoicePacketType.Audio, 0xFFFF_FFFF, sequence, [1, 2], clientToRelay);
        Assert.True(VoiceProtocol.TryOpenClientPacket(uplink, clientToRelay, out var header, out var payload));
        Assert.Equal(new VoiceClientHeader(VoicePacketType.Audio, 0xFFFF_FFFF, sequence), header);
        Assert.Equal([1, 2], payload.ToArray());

        var downlink = VoiceProtocol.SealRelayPacket(VoicePacketType.Audio, 0xFF, 0xFFFF, sequence, [1, 2], relayToClient);
        Assert.True(VoiceProtocol.TryOpenRelayPacket(downlink, relayToClient, out var relayHeader, out payload));
        Assert.Equal(new VoiceRelayHeader(VoicePacketType.Audio, 0xFF, 0xFFFF, sequence), relayHeader);
        Assert.Equal([1, 2], payload.ToArray());
    }

    [Fact]
    public void A_header_of_another_version_or_a_type_the_client_does_not_send_is_refused()
    {
        var hello = VoiceProtocol.SealClientPacket(VoicePacketType.Hello, 1, 1, [], CreateKey());
        Assert.True(VoiceProtocol.TryReadClientHeader(hello, out _));

        // The first byte of the previous format ("TVRN"), versions 1 and 3,
        // types that do not exist, and a Pong, which only the relay sends.
        foreach (var first in new byte[] { (byte)'T', 0x11, 0x31, 0x20, 0x26, 0x2F, 0x25 })
        {
            var changed = (byte[])hello.Clone();
            changed[0] = first;
            Assert.False(VoiceProtocol.TryReadClientHeader(changed, out _), $"First byte 0x{first:X2}.");
        }
    }

    [Fact]
    public void The_largest_payload_fits_either_direction_and_nothing_larger_is_taken()
    {
        var (clientToRelay, relayToClient) = VoiceProtocol.DeriveKeys(CreateKey());
        var largest = RandomNumberGenerator.GetBytes(VoiceProtocol.MaxAudioPayloadSize);

        var uplink = VoiceProtocol.SealClientPacket(VoicePacketType.Audio, 1, 1, largest, clientToRelay);
        Assert.Equal(VoiceProtocol.MaxDatagramSize, uplink.Length);
        Assert.True(VoiceProtocol.TryOpenClientPacket(uplink, clientToRelay, out _, out _));

        // The relay can always hand on what it took.
        var downlink = VoiceProtocol.SealRelayPacket(VoicePacketType.Audio, 0, 1, 1, largest, relayToClient);
        Assert.True(downlink.Length <= VoiceProtocol.MaxDatagramSize);
        Assert.True(VoiceProtocol.TryOpenRelayPacket(downlink, relayToClient, out _, out _));

        Assert.Throws<ArgumentException>(() => VoiceProtocol.SealClientPacket(
            VoicePacketType.Audio, 1, 1, new byte[VoiceProtocol.MaxAudioPayloadSize + 1], clientToRelay));

        // A datagram over the limit is refused even with a MAC that holds.
        var oversized = WithMac([.. uplink[..^VoiceProtocol.MacSize], 0, .. new byte[VoiceProtocol.MacSize]], clientToRelay);
        Assert.Equal(VoiceProtocol.MaxDatagramSize + 1, oversized.Length);
        Assert.False(VoiceProtocol.TryReadClientHeader(oversized, out _));
        Assert.False(VoiceProtocol.TryOpenClientPacket(oversized, clientToRelay, out _, out _));
        var oversizedDownlink = new byte[VoiceProtocol.MaxDatagramSize + 1];
        oversizedDownlink[0] = downlink[0];
        Assert.False(VoiceProtocol.TryOpenRelayPacket(WithMac(oversizedDownlink, relayToClient), relayToClient, out _, out _));

        // Too short for header and MAC.
        var shortest = VoiceProtocol.SealClientPacket(VoicePacketType.Goodbye, 1, 1, [], clientToRelay);
        Assert.True(VoiceProtocol.TryReadClientHeader(shortest, out _));
        Assert.False(VoiceProtocol.TryReadClientHeader(shortest[..^1], out _));
    }

    [Fact]
    public void Sealing_into_a_buffer_matches_sealing_into_a_new_array()
    {
        // The relay seals into one buffer it reuses instead of allocating
        // per packet and listener.
        var (clientToRelay, relayToClient) = VoiceProtocol.DeriveKeys(CreateKey());
        byte[] payload = [9, 8, 7, 6];
        var buffer = new byte[VoiceProtocol.MaxDatagramSize];

        var length = VoiceProtocol.SealRelayPacket(buffer, VoicePacketType.Audio, 3, 2, 42, payload, relayToClient);
        Assert.Equal(VoiceProtocol.SealRelayPacket(VoicePacketType.Audio, 3, 2, 42, payload, relayToClient), buffer[..length]);
        Assert.Throws<ArgumentException>(() =>
            VoiceProtocol.SealRelayPacket(new byte[length - 1], VoicePacketType.Audio, 3, 2, 42, payload, relayToClient));

        length = VoiceProtocol.SealClientPacket(buffer, VoicePacketType.Audio, 5, 42, payload, clientToRelay);
        Assert.Equal(VoiceProtocol.SealClientPacket(VoicePacketType.Audio, 5, 42, payload, clientToRelay), buffer[..length]);
        Assert.Throws<ArgumentException>(() =>
            VoiceProtocol.SealClientPacket(new byte[length - 1], VoicePacketType.Audio, 5, 42, payload, clientToRelay));
    }

    /// <summary>
    /// The measurement for package 13 of the roadmap ("Weniger Overhead je
    /// Voice-Frame", target: well below 45 bytes): what a 20 ms Opus frame at
    /// the default 32 kbit/s (80 bytes) costs on the wire, end-to-end
    /// encryption and transport together.
    /// </summary>
    /// <remarks>
    /// Uplink: version and type 1 + session 4 + sequence 6 + epoch tag 2 +
    /// 80 Opus + GCM tag 16 + MAC 8 = 117 bytes, 37 of them overhead.
    /// Downlink: version and type 1 + control count 1 + speaker 2 + sequence
    /// 6 + epoch tag 2 + 80 Opus + GCM tag 16 + MAC 8 = 116 bytes, 36 of them
    /// overhead. The previous format took 105 (relay AES-GCM header and tag
    /// 60, end-to-end version, epoch, nonce and tag 45) and 129 (another 24
    /// for the sender's id and sequence).
    /// </remarks>
    [Fact]
    public void Voice_frame_overhead_is_measured_below_40_bytes()
    {
        const int opusLength = VoiceProtocol.DefaultBitrate / 8 * VoiceProtocol.FrameSizeMs / 1000;
        var opus = RandomNumberGenerator.GetBytes(opusLength);
        var channel = Guid.NewGuid();
        var epoch = Guid.NewGuid();
        var sender = Guid.NewGuid();
        var epochKey = RandomNumberGenerator.GetBytes(32);
        // The client counts from the current time in milliseconds.
        var sequence = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var (clientToRelay, relayToClient) = VoiceProtocol.DeriveKeys(CreateKey());

        using var senderCipher = VoiceE2eeCrypto.CreateFrameCipher(epochKey, channel, epoch, sender);
        var frame = VoiceE2eeCrypto.EncryptFrame(senderCipher, channel, epoch, sender, sequence, opus);
        var uplink = VoiceProtocol.SealClientPacket(VoicePacketType.Audio, 0x1234_5678, sequence, frame, clientToRelay);

        // The relay checks the datagram and hands the frame on as it came.
        Assert.True(VoiceProtocol.TryOpenClientPacket(uplink, clientToRelay, out var header, out var relayed));
        var downlink = VoiceProtocol.SealRelayPacket(
            VoicePacketType.Audio, controlCount: 3, speaker: 2, header.Sequence, relayed, relayToClient);

        var uplinkOverhead = uplink.Length - opus.Length;
        var downlinkOverhead = downlink.Length - opus.Length;
        Assert.Equal(80, opus.Length);
        Assert.Equal(37, uplinkOverhead);
        Assert.Equal(36, downlinkOverhead);
        Assert.True(uplinkOverhead < 45 && downlinkOverhead < 45);

        // And the listener hears it.
        Assert.True(VoiceProtocol.TryOpenRelayPacket(downlink, relayToClient, out var received, out var payload));
        using var listenerCipher = VoiceE2eeCrypto.CreateFrameCipher(epochKey, channel, epoch, sender);
        var plaintext = new byte[VoiceE2eeCrypto.MaxFrameOpusSize];
        Assert.True(VoiceE2eeCrypto.TryDecryptFrame(
            payload, listenerCipher, channel, epoch, sender, received.Sequence, plaintext, out var length));
        Assert.Equal(opus, plaintext[..length]);
    }

    [Fact]
    public void KeyEncoding_RoundTrips()
    {
        var key = CreateKey();
        Assert.True(VoiceProtocol.TryDecodeKey(VoiceProtocol.EncodeKey(key), out var decodedKey));
        Assert.Equal(key, decodedKey);

        // Only a key of the right length.
        Assert.False(VoiceProtocol.TryDecodeKey(VoiceProtocol.EncodeKey(key.AsSpan(0, 16)), out _));
        Assert.False(VoiceProtocol.TryDecodeKey(null, out _));
    }

    [Fact]
    public void ReplayWindow_RejectsDuplicates_AndOldPackets()
    {
        var window = new VoiceReplayWindow();

        Assert.True(window.TryAccept(10));
        Assert.False(window.TryAccept(10));
        Assert.True(window.TryAccept(11));
        Assert.True(window.TryAccept(9));
        Assert.False(window.TryAccept(9));
        Assert.True(window.TryAccept(90));
        Assert.False(window.TryAccept(20));
        Assert.True(window.TryAccept(80));
    }

    [Fact]
    public void Client_control_payload_round_trips_and_is_as_large_as_a_challenge_pong()
    {
        Span<byte> control = stackalloc byte[VoiceProtocol.MaxControlPayloadSize];

        var length = VoiceProtocol.WriteClientControl(control, null);
        Assert.True(VoiceProtocol.TryReadClientControl(control[..length], out var response));
        Assert.Null(response);
        // Never smaller than the Pong it may be answered with.
        Assert.Equal(VoiceProtocol.MaxControlPayloadSize, length);

        length = VoiceProtocol.WriteClientControl(control, 0x0102030405060708UL);
        Assert.True(VoiceProtocol.TryReadClientControl(control[..length], out response));
        Assert.Equal(0x0102030405060708UL, response);

        // As datagrams: a Pong with a challenge (27 bytes) is smaller than the
        // smallest Hello or Keep-Alive the relay answers (28 bytes), so a
        // forged packet never comes back larger.
        Assert.Equal(27, VoiceProtocol.RelayPacketLength(VoiceProtocol.MaxControlPayloadSize));
        Assert.Equal(28, VoiceProtocol.ClientPacketLength(VoiceProtocol.MaxControlPayloadSize));
    }

    [Fact]
    public void Anything_but_a_complete_control_payload_is_refused()
    {
        Assert.False(VoiceProtocol.TryReadClientControl([], out var response));
        Assert.Null(response);

        // Only the marker: too short to be answered with a challenge.
        Assert.False(VoiceProtocol.TryReadClientControl([VoiceProtocol.ClientControlMarker], out _));

        Span<byte> control = stackalloc byte[VoiceProtocol.MaxControlPayloadSize + 1];
        VoiceProtocol.WriteClientControl(control, 7);
        Assert.False(VoiceProtocol.TryReadClientControl(control, out _));

        // Another layout than the one this relay knows.
        control[0] = 0x02;
        Assert.False(VoiceProtocol.TryReadClientControl(control[..VoiceProtocol.MaxControlPayloadSize], out _));
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, 77UL)]
    public void Pong_control_payload_round_trips(bool validated, ulong? challenge)
    {
        Span<byte> control = stackalloc byte[VoiceProtocol.MaxControlPayloadSize];
        var length = VoiceProtocol.WritePongControl(control, validated, challenge);

        VoiceProtocol.ReadPongControl(control[..length], out var readValidated, out var readChallenge);

        Assert.Equal(validated, readValidated);
        Assert.Equal(challenge, readChallenge);
        Assert.Equal(challenge is null ? 1 : VoiceProtocol.MaxControlPayloadSize, length);
    }

    [Fact]
    public void A_pong_control_payload_survives_sealing_and_an_empty_one_confirms_nothing()
    {
        var (_, relayToClient) = VoiceProtocol.DeriveKeys(CreateKey());
        var control = new byte[VoiceProtocol.MaxControlPayloadSize];
        var length = VoiceProtocol.WritePongControl(control, pathValidated: true, challenge: null);

        var withState = VoiceProtocol.SealRelayPacket(VoicePacketType.Pong, 0, 0, 1, control.AsSpan(0, length), relayToClient);
        Assert.True(VoiceProtocol.TryOpenRelayPacket(withState, relayToClient, out _, out var opened));
        VoiceProtocol.ReadPongControl(opened, out var validated, out _);
        Assert.True(validated);

        VoiceProtocol.ReadPongControl([], out validated, out var challenge);
        Assert.False(validated);
        Assert.Null(challenge);
    }

    /// <summary>Writes the MAC that holds for <paramref name="datagram"/> under <paramref name="key"/> into its last bytes.</summary>
    private static byte[] WithMac(byte[] datagram, byte[] key)
    {
        HMACSHA256.HashData(key, datagram[..^VoiceProtocol.MacSize])
            .AsSpan(0, VoiceProtocol.MacSize)
            .CopyTo(datagram.AsSpan(datagram.Length - VoiceProtocol.MacSize));
        return datagram;
    }
}

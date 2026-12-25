using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Inferno.Shared.Voice;

public enum VoicePacketType : byte
{
    Hello = 1,
    Audio = 2,
    KeepAlive = 3,
    Goodbye = 4,
    Pong = 5
}

/// <summary>Header of a datagram a client sends to the relay.</summary>
/// <param name="Session">The session's number from the voice ticket.</param>
/// <param name="Sequence">The client's counter (48 bits), shared by audio and control packets.</param>
public readonly record struct VoiceClientHeader(VoicePacketType Type, uint Session, long Sequence);

/// <summary>Header of a datagram the relay sends to a client.</summary>
/// <param name="ControlCount">
/// Relayed audio: the control packets (Hello, Keep-Alive) the relay accepted
/// from the speaker, modulo 256. They take numbers from the same counter as
/// audio frames, so a listener needs the count to tell a keep-alive from a
/// lost frame.
/// </param>
/// <param name="Speaker">Relayed audio: the speaker's number in the room (<c>VoicePeerDto.Index</c>); 0 on a Pong.</param>
/// <param name="Sequence">Relayed audio: the speaker's counter; a Pong: the relay's own for this session.</param>
public readonly record struct VoiceRelayHeader(VoicePacketType Type, byte ControlCount, ushort Speaker, long Sequence);

/// <summary>
/// The transport between clients and the relay. The audio inside is
/// end-to-end encrypted (<c>VoiceE2eeCrypto</c>); this layer only proves
/// where a datagram comes from: from the session (client to relay) or from
/// the relay (relay to client), with an HMAC-SHA-256 cut to
/// <see cref="MacSize"/> bytes under a key per direction, derived from the
/// session key. Encrypting the audio a second time hid nothing more and
/// cost 60 bytes per frame.
/// </summary>
/// <remarks>
/// Client to relay: version and type (1) · session (4) · sequence (6) ·
/// payload · MAC (8). Relay to client: version and type (1) · control count
/// (1) · speaker (2) · sequence (6) · payload · MAC (8). Numbers are big
/// endian.
/// </remarks>
public static class VoiceProtocol
{
    public const byte Version = 2;
    public const int KeySize = 32;
    public const int MacSize = 8;
    public const int SequenceSize = 6;
    public const long MaxSequence = (1L << 48) - 1;

    /// <summary>Version and type, session, sequence.</summary>
    public const int ClientHeaderSize = 1 + 4 + SequenceSize;

    /// <summary>Version and type, control count, speaker, sequence.</summary>
    public const int RelayHeaderSize = 1 + 1 + 2 + SequenceSize;

    public const int MaxDatagramSize = 1200;
    public const int SampleRate = 48_000;
    public const int FrameSizeMs = 20;
    public const int FrameSamples = SampleRate / 1000 * FrameSizeMs;
    public const int DefaultBitrate = 32_000;

    /// <summary>Largest payload (an end-to-end frame) that fits a datagram either way.</summary>
    public const int MaxAudioPayloadSize = MaxDatagramSize - ClientHeaderSize - MacSize;

    private static readonly byte[] ClientToRelayLabel = "inferno-voice-client-to-relay"u8.ToArray();
    private static readonly byte[] RelayToClientLabel = "inferno-voice-relay-to-client"u8.ToArray();

    /// <summary>
    /// First byte of a Hello or Keep-Alive payload (see
    /// <see cref="WriteClientControl"/>). It names the layout of the rest, so
    /// that a later layout can be told apart.
    /// </summary>
    public const byte ClientControlMarker = 0x01;

    /// <summary>Pong state bit: a challenge follows and is to be echoed in a Keep-Alive.</summary>
    public const byte PongCarriesChallenge = 0x01;

    /// <summary>Pong state bit: the relay sends this session's audio to the address the Pong went to.</summary>
    public const byte PongPathValidated = 0x02;

    public const int PathChallengeSize = 8;

    /// <summary>Largest control payload: one state byte and a challenge.</summary>
    public const int MaxControlPayloadSize = 1 + PathChallengeSize;

    /// <summary>
    /// Writes the payload of a Hello or Keep-Alive: the marker byte and
    /// the challenge the relay sent to this address (zero when there is none
    /// to answer). The relay only sends audio to an address that has echoed
    /// its challenge; without that, a member able to forge source addresses
    /// could point the audio of a whole room at a third party.
    /// </summary>
    /// <remarks>
    /// Always <see cref="MaxControlPayloadSize"/> bytes, so that the Pong
    /// carrying a challenge is never larger than the packet it answers: the
    /// relay must not turn a small forged packet into a bigger one.
    /// </remarks>
    public static int WriteClientControl(Span<byte> destination, ulong? challengeResponse)
    {
        destination[0] = ClientControlMarker;
        BinaryPrimitives.WriteUInt64LittleEndian(
            destination.Slice(1, PathChallengeSize),
            challengeResponse ?? 0);
        return MaxControlPayloadSize;
    }

    /// <summary>
    /// Reads what <see cref="WriteClientControl"/> wrote. False for anything
    /// else: the relay does not answer such a packet, because nothing in it
    /// could prove where it came from.
    /// </summary>
    public static bool TryReadClientControl(ReadOnlySpan<byte> payload, out ulong? challengeResponse)
    {
        challengeResponse = null;
        if (payload.Length != MaxControlPayloadSize || payload[0] != ClientControlMarker)
        {
            return false;
        }

        var response = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(1, PathChallengeSize));
        challengeResponse = response == 0 ? null : response;
        return true;
    }

    /// <summary>
    /// Writes the payload of a Pong: whether the relay sends audio to the
    /// address the Pong goes to, and the challenge to echo if it does not yet.
    /// </summary>
    public static int WritePongControl(Span<byte> destination, bool pathValidated, ulong? challenge)
    {
        var state = (byte)((pathValidated ? PongPathValidated : 0) | (challenge is null ? 0 : PongCarriesChallenge));
        if (state == 0)
        {
            return 0;
        }

        destination[0] = state;
        if (challenge is not { } value)
        {
            return 1;
        }

        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(1, PathChallengeSize), value);
        return MaxControlPayloadSize;
    }

    /// <summary>Reads what <see cref="WritePongControl"/> wrote.</summary>
    public static void ReadPongControl(
        ReadOnlySpan<byte> payload,
        out bool pathValidated,
        out ulong? challenge)
    {
        var state = payload.Length >= 1 ? payload[0] : (byte)0;
        pathValidated = (state & PongPathValidated) != 0;
        challenge = (state & PongCarriesChallenge) != 0 && payload.Length >= MaxControlPayloadSize
            ? BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(1, PathChallengeSize))
            : null;
    }

    /// <summary>
    /// The MAC keys of a session, one per direction: a datagram of one
    /// direction never passes as one of the other, so a relay packet sent
    /// back to the relay is worthless.
    /// </summary>
    public static (byte[] ClientToRelay, byte[] RelayToClient) DeriveKeys(ReadOnlySpan<byte> sessionKey)
    {
        if (sessionKey.Length != KeySize)
        {
            throw new ArgumentException("Voice key must be 32 bytes.", nameof(sessionKey));
        }

        var clientToRelay = new byte[KeySize];
        var relayToClient = new byte[KeySize];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, sessionKey, clientToRelay, [], ClientToRelayLabel);
        HKDF.DeriveKey(HashAlgorithmName.SHA256, sessionKey, relayToClient, [], RelayToClientLabel);
        return (clientToRelay, relayToClient);
    }

    public static int ClientPacketLength(int payloadLength) => ClientHeaderSize + payloadLength + MacSize;

    public static int RelayPacketLength(int payloadLength) => RelayHeaderSize + payloadLength + MacSize;

    public static byte[] SealClientPacket(
        VoicePacketType type,
        uint session,
        long sequence,
        ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> clientToRelayKey)
    {
        var datagram = new byte[ClientPacketLength(payload.Length)];
        SealClientPacket(datagram, type, session, sequence, payload, clientToRelayKey);
        return datagram;
    }

    /// <summary>Writes a client datagram into <paramref name="destination"/> and returns its length.</summary>
    public static int SealClientPacket(
        Span<byte> destination,
        VoicePacketType type,
        uint session,
        long sequence,
        ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> clientToRelayKey)
    {
        if (type is not (VoicePacketType.Hello or VoicePacketType.Audio or VoicePacketType.KeepAlive or VoicePacketType.Goodbye))
        {
            throw new ArgumentException("Clients send Hello, Audio, Keep-Alive and Goodbye only.", nameof(type));
        }

        var length = ClientPacketLength(payload.Length);
        CheckPacket(destination, length, sequence);
        var datagram = destination[..length];
        datagram[0] = TypeByte(type);
        BinaryPrimitives.WriteUInt32BigEndian(datagram.Slice(1, 4), session);
        WriteSequence(datagram.Slice(5, SequenceSize), sequence);
        payload.CopyTo(datagram[ClientHeaderSize..]);
        WriteMac(clientToRelayKey, datagram);
        return length;
    }

    /// <summary>The header of a client datagram, read before the session (and its key) is looked up; nothing is verified yet.</summary>
    public static bool TryReadClientHeader(ReadOnlySpan<byte> datagram, out VoiceClientHeader header)
    {
        header = default;
        if (datagram.Length < ClientHeaderSize + MacSize || datagram.Length > MaxDatagramSize ||
            !TryReadType(datagram[0], out var type) || type == VoicePacketType.Pong)
        {
            return false;
        }

        header = new VoiceClientHeader(
            type,
            BinaryPrimitives.ReadUInt32BigEndian(datagram.Slice(1, 4)),
            ReadSequence(datagram.Slice(5, SequenceSize)));
        return true;
    }

    /// <summary>A client datagram whose MAC holds under the session's client-to-relay key, and its payload.</summary>
    public static bool TryOpenClientPacket(
        ReadOnlySpan<byte> datagram,
        ReadOnlySpan<byte> clientToRelayKey,
        out VoiceClientHeader header,
        out ReadOnlySpan<byte> payload)
    {
        payload = default;
        if (!TryReadClientHeader(datagram, out header) || !MacHolds(clientToRelayKey, datagram))
        {
            return false;
        }

        payload = datagram[ClientHeaderSize..^MacSize];
        return true;
    }

    /// <summary>Writes a relay datagram (relayed audio or a Pong) into <paramref name="destination"/> and returns its length.</summary>
    public static int SealRelayPacket(
        Span<byte> destination,
        VoicePacketType type,
        byte controlCount,
        ushort speaker,
        long sequence,
        ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> relayToClientKey)
    {
        if (type is not (VoicePacketType.Audio or VoicePacketType.Pong))
        {
            throw new ArgumentException("The relay sends Audio and Pong only.", nameof(type));
        }

        var length = RelayPacketLength(payload.Length);
        CheckPacket(destination, length, sequence);
        var datagram = destination[..length];
        datagram[0] = TypeByte(type);
        datagram[1] = controlCount;
        BinaryPrimitives.WriteUInt16BigEndian(datagram.Slice(2, 2), speaker);
        WriteSequence(datagram.Slice(4, SequenceSize), sequence);
        payload.CopyTo(datagram[RelayHeaderSize..]);
        WriteMac(relayToClientKey, datagram);
        return length;
    }

    public static byte[] SealRelayPacket(
        VoicePacketType type,
        byte controlCount,
        ushort speaker,
        long sequence,
        ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> relayToClientKey)
    {
        var datagram = new byte[RelayPacketLength(payload.Length)];
        SealRelayPacket(datagram, type, controlCount, speaker, sequence, payload, relayToClientKey);
        return datagram;
    }

    /// <summary>A relay datagram whose MAC holds under the session's relay-to-client key, and its payload.</summary>
    public static bool TryOpenRelayPacket(
        ReadOnlySpan<byte> datagram,
        ReadOnlySpan<byte> relayToClientKey,
        out VoiceRelayHeader header,
        out ReadOnlySpan<byte> payload)
    {
        header = default;
        payload = default;
        if (datagram.Length < RelayHeaderSize + MacSize || datagram.Length > MaxDatagramSize ||
            !TryReadType(datagram[0], out var type) || type is not (VoicePacketType.Audio or VoicePacketType.Pong) ||
            !MacHolds(relayToClientKey, datagram))
        {
            return false;
        }

        header = new VoiceRelayHeader(
            type,
            datagram[1],
            BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(2, 2)),
            ReadSequence(datagram.Slice(4, SequenceSize)));
        payload = datagram[RelayHeaderSize..^MacSize];
        return true;
    }

    private static byte TypeByte(VoicePacketType type) => (byte)((Version << 4) | (byte)type);

    private static bool TryReadType(byte value, out VoicePacketType type)
    {
        type = (VoicePacketType)(value & 0x0F);
        return value >> 4 == Version &&
               type is VoicePacketType.Hello or VoicePacketType.Audio or VoicePacketType.KeepAlive or
                   VoicePacketType.Goodbye or VoicePacketType.Pong;
    }

    private static void CheckPacket(Span<byte> destination, int length, long sequence)
    {
        if (length > MaxDatagramSize)
        {
            throw new ArgumentException("Voice payload is too large.");
        }

        if (destination.Length < length)
        {
            throw new ArgumentException("The destination is too small for the packet.", nameof(destination));
        }

        if (sequence is < 0 or > MaxSequence)
        {
            throw new ArgumentOutOfRangeException(nameof(sequence));
        }
    }

    private static void WriteSequence(Span<byte> destination, long sequence)
    {
        BinaryPrimitives.WriteUInt16BigEndian(destination[..2], (ushort)(sequence >> 32));
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(2, 4), (uint)sequence);
    }

    private static long ReadSequence(ReadOnlySpan<byte> source) =>
        ((long)BinaryPrimitives.ReadUInt16BigEndian(source[..2]) << 32) |
        BinaryPrimitives.ReadUInt32BigEndian(source.Slice(2, 4));

    private static void WriteMac(ReadOnlySpan<byte> key, Span<byte> datagram)
    {
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(key, datagram[..^MacSize], mac);
        mac[..MacSize].CopyTo(datagram[^MacSize..]);
    }

    private static bool MacHolds(ReadOnlySpan<byte> key, ReadOnlySpan<byte> datagram)
    {
        if (key.Length != KeySize)
        {
            return false;
        }

        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(key, datagram[..^MacSize], mac);
        return CryptographicOperations.FixedTimeEquals(mac[..MacSize], datagram[^MacSize..]);
    }

    public static string EncodeKey(ReadOnlySpan<byte> key) => Base64Url.Encode(key);

    public static bool TryDecodeKey(string? encoded, out byte[] key)
    {
        key = [];
        if (!Base64Url.TryDecode(encoded, out var bytes) || bytes.Length != KeySize)
        {
            return false;
        }

        key = bytes;
        return true;
    }
}

public sealed class VoiceReplayWindow
{
    private readonly Lock _sync = new();
    private long _highest = -1;
    private ulong _seen;

    public bool TryAccept(long sequence)
    {
        if (sequence < 0)
        {
            return false;
        }

        lock (_sync)
        {
            if (_highest < 0)
            {
                _highest = sequence;
                _seen = 1;
                return true;
            }

            if (sequence > _highest)
            {
                var shift = sequence - _highest;
                _seen = shift >= 64 ? 1UL : (_seen << (int)shift) | 1UL;
                _highest = sequence;
                return true;
            }

            var age = _highest - sequence;
            if (age >= 64)
            {
                return false;
            }

            var mask = 1UL << (int)age;
            if ((_seen & mask) != 0)
            {
                return false;
            }

            _seen |= mask;
            return true;
        }
    }
}

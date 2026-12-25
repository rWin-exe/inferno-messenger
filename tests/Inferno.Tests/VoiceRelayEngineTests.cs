using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Services;
using Inferno.Shared.Crypto;
using Inferno.Shared.Voice;
using Xunit;

namespace Inferno.Tests;

public sealed class VoiceRelayEngineTests
{
    private static readonly SocketAddress SpeakerAddress = new IPEndPoint(IPAddress.Parse("192.0.2.10"), 40_000).Serialize();
    private static readonly SocketAddress ListenerAddress = new IPEndPoint(IPAddress.Parse("192.0.2.20"), 40_001).Serialize();
    private static readonly SocketAddress OtherAddress = new IPEndPoint(IPAddress.Parse("198.51.100.5"), 40_002).Serialize();

    [Fact]
    public async Task Audio_reaches_listeners_whose_path_is_validated_and_nobody_else()
    {
        var relay = new Relay();
        var speaker = relay.Join(SpeakerAddress);
        var listener = relay.Join(ListenerAddress);
        var unreachable = relay.Join(endpoint: null);

        await relay.ProcessAsync(speaker.Seal(VoicePacketType.Audio, [1, 2, 3]), SpeakerAddress);

        var sent = Assert.Single(relay.Sender.Sent);
        Assert.Equal(ListenerAddress, sent.Destination);
        Assert.True(VoiceProtocol.TryOpenRelayPacket(sent.Datagram, listener.Session.RelayToClientKey, out var header, out _));
        Assert.Equal(VoicePacketType.Audio, header.Type);
        // Sealed for this listener, under the relay's key: it passes neither
        // as a packet of the listener's own nor as one for somebody else.
        Assert.False(VoiceProtocol.TryOpenClientPacket(sent.Datagram, listener.Session.ClientToRelayKey, out _, out _));
        Assert.False(VoiceProtocol.TryOpenRelayPacket(sent.Datagram, speaker.Session.RelayToClientKey, out _, out _));
        Assert.Null(unreachable.Session.Endpoint);
        Assert.Equal(1, relay.Stats.PacketsRelayed);
    }

    [Fact]
    public async Task Relayed_audio_carries_the_speakers_index_sequence_and_control_count_and_the_frame_unchanged()
    {
        var relay = new Relay();
        var listener = relay.Join(ListenerAddress);
        var speaker = relay.Join(SpeakerAddress);
        // Numbers in the room by join order: the speaker is not the first.
        Assert.Equal(1, listener.Session.Index);
        Assert.Equal(2, speaker.Session.Index);

        // A Hello and a Keep-Alive take numbers from the speaker's counter.
        await relay.ProcessAsync(speaker.SealControl(VoicePacketType.Hello, null), SpeakerAddress);
        await relay.ProcessAsync(speaker.SealControl(VoicePacketType.KeepAlive, null), SpeakerAddress);
        relay.Sender.Sent.Clear();

        // An end-to-end frame, sealed under the frame's own number: the relay
        // cannot open it and hands it on as it came.
        var channel = Guid.NewGuid();
        var epoch = Guid.NewGuid();
        var epochKey = RandomNumberGenerator.GetBytes(32);
        byte[] opus = [0xF8, 1, 2, 3, 4, 5];
        var sequence = speaker.NextSequence;
        using var speakerCipher = VoiceE2eeCrypto.CreateFrameCipher(epochKey, channel, epoch, speaker.Session.UserId);
        var frame = VoiceE2eeCrypto.EncryptFrame(speakerCipher, channel, epoch, speaker.Session.UserId, sequence, opus);
        var uplink = speaker.Seal(VoicePacketType.Audio, frame);
        await relay.ProcessAsync(uplink, SpeakerAddress);

        var sent = Assert.Single(relay.Sender.Sent);
        Assert.True(VoiceProtocol.TryOpenRelayPacket(sent.Datagram, listener.Session.RelayToClientKey, out var header, out var payload));
        Assert.Equal(
            new VoiceRelayHeader(VoicePacketType.Audio, ControlCount: 2, Speaker: speaker.Session.Index, Sequence: sequence),
            header);
        Assert.Equal(frame, payload.ToArray());
        // The relay's header is one byte shorter than the client's.
        Assert.Equal(uplink.Length - 1, sent.Datagram.Length);

        // The listener opens it with the key of the member the index names,
        // under the number the relay passed on.
        using var listenerCipher = VoiceE2eeCrypto.CreateFrameCipher(epochKey, channel, epoch, speaker.Session.UserId);
        var plaintext = new byte[VoiceE2eeCrypto.MaxFrameOpusSize];
        Assert.True(VoiceE2eeCrypto.TryDecryptFrame(
            sent.Datagram.AsSpan(VoiceProtocol.RelayHeaderSize, frame.Length),
            listenerCipher,
            channel,
            epoch,
            speaker.Session.UserId,
            header.Sequence,
            plaintext,
            out var length));
        Assert.Equal(opus, plaintext[..length]);

        // The count is one byte: it goes on modulo 256.
        speaker.Session.ControlPackets = 300;
        relay.Sender.Sent.Clear();
        await relay.ProcessAsync(speaker.Seal(VoicePacketType.Audio, [7]), SpeakerAddress);
        Assert.True(VoiceProtocol.TryOpenRelayPacket(
            Assert.Single(relay.Sender.Sent).Datagram, listener.Session.RelayToClientKey, out header, out _));
        Assert.Equal(300 % 256, header.ControlCount);
    }

    [Fact]
    public async Task A_speaker_without_a_validated_path_is_not_relayed()
    {
        var relay = new Relay();
        var speaker = relay.Join(endpoint: null);
        relay.Join(ListenerAddress);

        await relay.ProcessAsync(speaker.Seal(VoicePacketType.Audio, [1, 2, 3]), SpeakerAddress);

        Assert.Empty(relay.Sender.Sent);
        Assert.Equal(1, relay.Stats.PacketsDropped);
    }

    [Fact]
    public async Task A_control_packet_without_the_control_payload_gets_no_answer()
    {
        var relay = new Relay();
        var client = relay.Join(endpoint: null);

        // What a client without path validation sends. Nothing in it could
        // prove where it came from, so the relay stays silent.
        await relay.ProcessAsync(client.Seal(VoicePacketType.Hello, []), ListenerAddress);
        await relay.ProcessAsync(client.Seal(VoicePacketType.KeepAlive, [1, 2, 3]), ListenerAddress);

        Assert.Empty(relay.Sender.Sent);
        Assert.Null(client.Session.Endpoint);
        Assert.Null(client.Session.PendingEndpoint);
        Assert.Equal(2, relay.Stats.PacketsDropped);
        Assert.Equal(0, Interlocked.Read(ref client.Session.ControlPackets));
    }

    [Fact]
    public async Task A_hello_is_challenged_and_the_answer_validates_the_path()
    {
        var relay = new Relay();
        var client = relay.Join(endpoint: null);

        var hello = client.SealControl(VoicePacketType.Hello, null);
        await relay.ProcessAsync(hello, ListenerAddress);

        var challengePong = Assert.Single(relay.Sender.Sent);
        Assert.Equal(ListenerAddress, challengePong.Destination);
        // No gain for forged packets: the answer (27 bytes) is not larger
        // than the request (28).
        Assert.True(challengePong.Datagram.Length <= hello.Length);
        var challenge = ReadChallenge(client, challengePong.Datagram, expectValidated: false);
        Assert.NotNull(challenge);
        Assert.Null(client.Session.Endpoint);

        relay.Sender.Sent.Clear();
        await relay.ProcessAsync(client.SealControl(VoicePacketType.KeepAlive, challenge), ListenerAddress);

        var confirmed = Assert.Single(relay.Sender.Sent);
        Assert.Null(ReadChallenge(client, confirmed.Datagram, expectValidated: true));
        Assert.Equal(ListenerAddress, client.Session.Endpoint);
    }

    [Fact]
    public async Task The_answer_only_counts_from_the_address_that_was_challenged()
    {
        var relay = new Relay();
        var client = relay.Join(endpoint: null);

        await relay.ProcessAsync(client.SealControl(VoicePacketType.Hello, null), ListenerAddress);
        var challenge = ReadChallenge(client, relay.Sender.Sent[0].Datagram, expectValidated: false);

        // The challenge went to one address; echoing it from another proves
        // nothing about that other address.
        relay.Sender.Sent.Clear();
        await relay.ProcessAsync(client.SealControl(VoicePacketType.KeepAlive, challenge), OtherAddress);

        Assert.Null(client.Session.Endpoint);
        var pong = Assert.Single(relay.Sender.Sent);
        Assert.Equal(OtherAddress, pong.Destination);
        var otherChallenge = ReadChallenge(client, pong.Datagram, expectValidated: false);
        Assert.NotNull(otherChallenge);
        Assert.NotEqual(challenge, otherChallenge);
    }

    [Fact]
    public async Task Audio_from_a_new_address_is_relayed_and_challenges_that_address_at_most_once_per_interval()
    {
        var relay = new Relay();
        var speaker = relay.Join(SpeakerAddress);
        relay.Join(ListenerAddress);

        var frame = new byte[60];
        await relay.ProcessAsync(speaker.Seal(VoicePacketType.Audio, frame), OtherAddress);
        await relay.ProcessAsync(speaker.Seal(VoicePacketType.Audio, frame), OtherAddress);

        Assert.Equal(2, relay.Sender.Sent.Count(sent => sent.Destination.Equals(ListenerAddress)));
        var challenges = relay.Sender.Sent.Where(sent => sent.Destination.Equals(OtherAddress)).ToArray();
        Assert.Single(challenges);
        Assert.Equal(SpeakerAddress, speaker.Session.Endpoint);

        relay.Clock.Advance(VoiceRelayEngine.AudioChallengeInterval + TimeSpan.FromMilliseconds(1));
        await relay.ProcessAsync(speaker.Seal(VoicePacketType.Audio, frame), OtherAddress);
        Assert.Equal(2, relay.Sender.Sent.Count(sent => sent.Destination.Equals(OtherAddress)));
    }

    [Fact]
    public async Task A_tiny_audio_packet_from_a_new_address_gets_no_larger_challenge_back()
    {
        var relay = new Relay();
        var speaker = relay.Join(SpeakerAddress);
        relay.Join(ListenerAddress);

        var tiny = speaker.Seal(VoicePacketType.Audio, [1]);
        Assert.True(tiny.Length < VoiceProtocol.RelayPacketLength(VoiceProtocol.MaxControlPayloadSize));
        await relay.ProcessAsync(tiny, OtherAddress);

        Assert.DoesNotContain(relay.Sender.Sent, sent => sent.Destination.Equals(OtherAddress));
    }

    [Fact]
    public async Task Goodbye_closes_the_session_and_reports_it()
    {
        var relay = new Relay();
        var client = relay.Join(SpeakerAddress);
        VoiceSession? closed = null;
        relay.Engine.SessionClosed = session => closed = session;

        await relay.ProcessAsync(client.Seal(VoicePacketType.Goodbye, []), SpeakerAddress);

        Assert.Same(client.Session, closed);
        Assert.Null(relay.Sessions.GetByNumber(client.Session.Number));
    }

    [Fact]
    public async Task Malformed_replayed_and_foreign_datagrams_are_dropped()
    {
        var relay = new Relay();
        var speaker = relay.Join(SpeakerAddress);
        var listener = relay.Join(ListenerAddress);
        var number = speaker.Session.Number;

        var audio = speaker.Seal(VoicePacketType.Audio, [1, 2, 3]);
        await relay.ProcessAsync(audio, SpeakerAddress);
        await relay.ProcessAsync(audio, SpeakerAddress); // replay
        await relay.ProcessAsync(new byte[10], SpeakerAddress); // too short
        await relay.ProcessAsync(new byte[VoiceProtocol.MaxDatagramSize + 1], SpeakerAddress); // too long
        await relay.ProcessAsync(
            VoiceProtocol.SealClientPacket(VoicePacketType.Audio, relay.UnusedNumber(), 1, [1], new byte[VoiceProtocol.KeySize]),
            SpeakerAddress); // unknown session
        await relay.ProcessAsync(
            VoiceProtocol.SealClientPacket(VoicePacketType.Audio, number, 99, [1], new byte[VoiceProtocol.KeySize]),
            SpeakerAddress); // wrong key
        await relay.ProcessAsync(
            VoiceProtocol.SealClientPacket(VoicePacketType.Audio, number, 100, [1], listener.Session.ClientToRelayKey),
            SpeakerAddress); // another member's key
        await relay.ProcessAsync(
            VoiceProtocol.SealClientPacket(VoicePacketType.Audio, number, 101, [1], speaker.Session.RelayToClientKey),
            SpeakerAddress); // the key of the relay's direction
        await relay.ProcessAsync(ReflectedRelayPacket(speaker.Session), SpeakerAddress); // one of the relay's own packets sent back

        Assert.Single(relay.Sender.Sent);
        Assert.Equal(1, relay.Stats.PacketsReceived);
        Assert.Equal(8, relay.Stats.PacketsDropped);

        // None of them counted: had one moved the replay window ahead, the
        // speaker's next packet would be refused as too old.
        await relay.ProcessAsync(speaker.Seal(VoicePacketType.Audio, [4]), SpeakerAddress);
        Assert.Equal(2, relay.Sender.Sent.Count);
    }

    [Fact]
    public async Task Relaying_a_frame_allocates_nothing()
    {
        var relay = new Relay(new DiscardingSender());
        var speaker = relay.Join(SpeakerAddress);
        for (var index = 0; index < 4; index++)
        {
            relay.Join(new IPEndPoint(IPAddress.Parse("192.0.2.20"), 41_000 + index).Serialize());
        }

        // Twice this many packets are sent; a session may send 100 per second.
        const int frames = 40;
        var datagrams = new byte[frames * 2][];
        for (var index = 0; index < datagrams.Length; index++)
        {
            datagrams[index] = speaker.Seal(VoicePacketType.Audio, new byte[80]);
        }

        // Warm-up: JIT, the MAC keys of every session, the pooled state machines.
        for (var index = 0; index < frames; index++)
        {
            await relay.ProcessAsync(datagrams[index], SpeakerAddress);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = frames; index < datagrams.Length; index++)
        {
            var pending = relay.ProcessAsync(datagrams[index], SpeakerAddress);
            Assert.True(pending.IsCompletedSuccessfully);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(frames * 2 * 4, relay.Stats.PacketsRelayed);
        // The loop that preceded this engine allocated about 1 KB per frame.
        Assert.Equal(0, allocated);
    }

    private static ulong? ReadChallenge(Member member, byte[] datagram, bool expectValidated)
    {
        Assert.True(VoiceProtocol.TryOpenRelayPacket(datagram, member.Session.RelayToClientKey, out var header, out var payload));
        Assert.Equal(VoicePacketType.Pong, header.Type);
        // A Pong names no speaker.
        Assert.Equal(0, header.Speaker);
        VoiceProtocol.ReadPongControl(payload, out var validated, out var challenge);
        Assert.Equal(expectValidated, validated);
        return challenge;
    }

    /// <summary>
    /// A packet the relay sends to <paramref name="session"/>, sent back to
    /// the relay. Its first bytes are chosen so that the relay reads the
    /// session's own number from them: only the key of the other direction
    /// keeps it out.
    /// </summary>
    private static byte[] ReflectedRelayPacket(VoiceSession session)
    {
        var number = session.Number;
        var datagram = VoiceProtocol.SealRelayPacket(
            VoicePacketType.Audio,
            controlCount: (byte)(number >> 24),
            speaker: (ushort)(number >> 8),
            sequence: (long)(byte)number << 40,
            [1, 2, 3],
            session.RelayToClientKey);

        Assert.True(VoiceProtocol.TryReadClientHeader(datagram, out var misread));
        Assert.Equal(VoicePacketType.Audio, misread.Type);
        Assert.Equal(number, misread.Session);
        return datagram;
    }

    private sealed class Relay
    {
        private readonly Guid _channelId = Guid.NewGuid();

        public Relay(IVoiceDatagramSender? sender = null)
        {
            Clock = new ManualClock();
            Sessions = new VoiceSessionManager(NullLogger<VoiceSessionManager>.Instance, Clock);
            Stats = new VoiceRelayStats();
            Engine = new VoiceRelayEngine(
                Sessions,
                Stats,
                Clock,
                NullLogger.Instance);
            SenderOverride = sender;
        }

        public ManualClock Clock { get; }
        public VoiceSessionManager Sessions { get; }
        public VoiceRelayStats Stats { get; }
        public VoiceRelayEngine Engine { get; }
        public RecordingSender Sender { get; } = new();
        private IVoiceDatagramSender? SenderOverride { get; }

        public Member Join(SocketAddress? endpoint)
        {
            var session = Sessions.Create(Guid.NewGuid(), _channelId, Guid.NewGuid().ToString("N"), 32);
            session.Endpoint = endpoint;
            return new Member(session);
        }

        /// <summary>A session number no open session has.</summary>
        public uint UnusedNumber()
        {
            uint number = 1;
            while (Sessions.GetByNumber(number) is not null)
            {
                number++;
            }

            return number;
        }

        public ValueTask ProcessAsync(byte[] datagram, SocketAddress source) =>
            Engine.ProcessAsync(SenderOverride ?? Sender, datagram, source, CancellationToken.None);
    }

    private sealed class Member(VoiceSession session)
    {
        private long _sequence;

        public VoiceSession Session { get; } = session;

        /// <summary>The number <see cref="Seal"/> gives the next packet.</summary>
        public long NextSequence => _sequence;

        public byte[] Seal(VoicePacketType type, byte[] payload) =>
            VoiceProtocol.SealClientPacket(type, Session.Number, _sequence++, payload, Session.ClientToRelayKey);

        public byte[] SealControl(VoicePacketType type, ulong? challengeResponse)
        {
            var control = new byte[VoiceProtocol.MaxControlPayloadSize];
            var length = VoiceProtocol.WriteClientControl(control, challengeResponse);
            return Seal(type, control[..length]);
        }
    }

    private sealed class RecordingSender : IVoiceDatagramSender
    {
        public List<(byte[] Datagram, SocketAddress Destination)> Sent { get; } = [];

        public ValueTask<int> SendAsync(
            ReadOnlyMemory<byte> datagram,
            SocketAddress destination,
            CancellationToken cancellationToken)
        {
            Sent.Add((datagram.ToArray(), VoicePathValidator.Clone(destination)));
            return ValueTask.FromResult(datagram.Length);
        }
    }

    private sealed class DiscardingSender : IVoiceDatagramSender
    {
        public ValueTask<int> SendAsync(
            ReadOnlyMemory<byte> datagram,
            SocketAddress destination,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(datagram.Length);
    }

    internal sealed class ManualClock : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerSecond;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public override DateTimeOffset GetUtcNow() =>
            new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero) + TimeSpan.FromTicks(_ticks);

        public void Advance(TimeSpan time) => _ticks += time.Ticks;
    }
}

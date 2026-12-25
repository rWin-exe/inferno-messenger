using System.Net;
using System.Runtime.CompilerServices;
using Inferno.Shared.Voice;

namespace Inferno.Server.Services;

/// <summary>Sends one datagram; the relay's socket in production, a recorder in tests.</summary>
public interface IVoiceDatagramSender
{
    ValueTask<int> SendAsync(
        ReadOnlyMemory<byte> datagram,
        SocketAddress destination,
        CancellationToken cancellationToken);
}

/// <summary>
/// The relay's work for one datagram: authenticate it, validate where it came
/// from, answer control packets and fan audio out to the rest of the room.
/// </summary>
/// <remarks>
/// <para>
/// Separate from the socket loop in <see cref="VoiceRelayService"/> so that it
/// can be tested and measured without a network. One instance handles one
/// datagram at a time: the buffers below are reused for every packet, and the
/// per-session state it touches (cipher, replay window, endpoint) belongs to
/// this loop alone.
/// </para>
/// <para>
/// Nothing here allocates per packet. The previous loop allocated about 1 KB
/// for every relayed frame (the datagram, its sender's address, two copies of
/// the payload and the list of listeners), at 50 frames per second and
/// speaker.
/// </para>
/// </remarks>
public sealed class VoiceRelayEngine(
    VoiceSessionManager sessions,
    VoiceRelayStats stats,
    TimeProvider timeProvider,
    ILogger logger)
{
    /// <summary>Shortest time between two challenges that audio from an unknown address triggers.</summary>
    internal static readonly TimeSpan AudioChallengeInterval = TimeSpan.FromMilliseconds(250);

    private static readonly int ChallengePongLength =
        VoiceProtocol.RelayPacketLength(VoiceProtocol.MaxControlPayloadSize);

    private readonly byte[] _sendBuffer = new byte[VoiceProtocol.MaxDatagramSize];

    /// <summary>Raised after a client said Goodbye and its session was removed.</summary>
    public Action<VoiceSession>? SessionClosed { get; set; }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask ProcessAsync(
        IVoiceDatagramSender sender,
        ReadOnlyMemory<byte> datagram,
        SocketAddress source,
        CancellationToken cancellationToken)
    {
        if (!TryAccept(datagram.Span, out var session, out var header, out var payloadLength))
        {
            stats.Dropped();
            return;
        }

        // The payload lies in the datagram itself; nothing is decrypted here
        // (the audio is end-to-end encrypted), only authenticated.
        var payload = datagram.Slice(VoiceProtocol.ClientHeaderSize, payloadLength);

        stats.Received(datagram.Length);
        session.LastSeenTimestamp = timeProvider.GetTimestamp();

        switch (header.Type)
        {
            case VoicePacketType.Hello:
            case VoicePacketType.KeepAlive:
                if (!VoiceProtocol.TryReadClientControl(payload.Span, out var challengeResponse))
                {
                    // No Pong: a client that does not take part in path
                    // validation sees the connection fail instead of
                    // talking into the void.
                    stats.Dropped();
                    return;
                }

                Interlocked.Increment(ref session.ControlPackets);
                await SendPongAsync(
                    sender,
                    session,
                    source,
                    VoicePathValidator.OnControlPacket(session, source, challengeResponse),
                    cancellationToken);
                return;

            case VoicePacketType.Goodbye:
                // Only this session: a Goodbye racing a new JoinVoice of the
                // same user must not take the new session with it.
                if (sessions.Remove(session))
                {
                    SessionClosed?.Invoke(session);
                }

                return;

            case VoicePacketType.Audio:
                if (payloadLength < 1 || payloadLength > VoiceProtocol.MaxAudioPayloadSize)
                {
                    stats.Dropped();
                    return;
                }

                // A challenge is never larger than the packet that caused
                // it (no gain for forged packets), and audio from an unknown
                // address asks for one at most a few times a second.
                if (!VoicePathValidator.IsCurrent(session, source))
                {
                    VoicePathValidator.Challenge(session, source);
                    if (datagram.Length >= ChallengePongLength && AudioChallengeDue(session))
                    {
                        await SendPongAsync(sender, session, source, VoicePathState.Challenged, cancellationToken);
                    }
                }

                if (session.Endpoint is null)
                {
                    // Not reachable (yet): taking part in one direction only
                    // would let others hear someone who hears nothing.
                    stats.Dropped();
                    return;
                }

                await RelayAsync(sender, session, header.Sequence, payload, cancellationToken);
                return;
        }
    }

    /// <summary>
    /// Authenticates the datagram (its payload stays where it is). Cheap
    /// checks come first: a datagram for an unknown session never reaches the
    /// MAC. The relay's own packets are sealed under the other direction's
    /// key, so one sent back to the relay does not pass.
    /// </summary>
    private bool TryAccept(
        ReadOnlySpan<byte> datagram,
        out VoiceSession session,
        out VoiceClientHeader header,
        out int payloadLength)
    {
        session = null!;
        payloadLength = 0;
        if (!VoiceProtocol.TryReadClientHeader(datagram, out header) ||
            sessions.GetByNumber(header.Session) is not { } found)
        {
            return false;
        }

        session = found;
        if (!VoiceProtocol.TryOpenClientPacket(datagram, session.ClientToRelayKey, out header, out var payload))
        {
            return false;
        }

        payloadLength = payload.Length;
        return session.Replay.TryAccept(header.Sequence) &&
               session.AllowPacket(timeProvider);
    }

    private bool AudioChallengeDue(VoiceSession session)
    {
        var now = timeProvider.GetTimestamp();
        if (session.LastAudioChallengeTimestamp != 0 &&
            timeProvider.GetElapsedTime(session.LastAudioChallengeTimestamp, now) < AudioChallengeInterval)
        {
            return false;
        }

        session.LastAudioChallengeTimestamp = now;
        return true;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SendPongAsync(
        IVoiceDatagramSender sender,
        VoiceSession session,
        SocketAddress destination,
        VoicePathState state,
        CancellationToken cancellationToken)
    {
        var length = SealPong(session, state);
        try
        {
            await sender.SendAsync(_sendBuffer.AsMemory(0, length), destination, cancellationToken);
        }
        catch (Exception exception) when (exception is System.Net.Sockets.SocketException or ObjectDisposedException)
        {
            logger.LogDebug(exception, "Could not send voice pong to {UserId}.", session.UserId);
        }
    }

    private int SealPong(VoiceSession session, VoicePathState state)
    {
        Span<byte> control = stackalloc byte[VoiceProtocol.MaxControlPayloadSize];
        var controlLength = VoiceProtocol.WritePongControl(
            control,
            pathValidated: state == VoicePathState.Validated,
            challenge: state == VoicePathState.Challenged ? session.PendingChallenge : null);

        return VoiceProtocol.SealRelayPacket(
            _sendBuffer,
            VoicePacketType.Pong,
            controlCount: 0,
            speaker: 0,
            Interlocked.Increment(ref session.OutboundSequence),
            control[..controlLength],
            session.RelayToClientKey);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask RelayAsync(
        IVoiceDatagramSender sender,
        VoiceSession speaker,
        long speakerSequence,
        ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken)
    {
        var roster = sessions.GetRoster(speaker.ChannelId);
        if (roster.Length < 2)
        {
            return;
        }

        var controlCount = (byte)(Interlocked.Read(ref speaker.ControlPackets) & 0xFF);

        foreach (var listener in roster)
        {
            if (ReferenceEquals(listener, speaker) || listener.Endpoint is not { } destination)
            {
                continue;
            }

            // The end-to-end frame as it came, with a MAC under the listener's
            // key; the send completes before the buffer is reused.
            var length = VoiceProtocol.SealRelayPacket(
                _sendBuffer,
                VoicePacketType.Audio,
                controlCount,
                speaker.Index,
                speakerSequence,
                frame.Span,
                listener.RelayToClientKey);

            try
            {
                await sender.SendAsync(_sendBuffer.AsMemory(0, length), destination, cancellationToken);
                stats.Relayed(length);
            }
            catch (Exception exception) when (exception is System.Net.Sockets.SocketException or ObjectDisposedException)
            {
                logger.LogDebug(exception, "Could not send voice packet to {UserId}.", listener.UserId);
            }
        }
    }
}

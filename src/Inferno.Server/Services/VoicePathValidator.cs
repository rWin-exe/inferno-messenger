using System.Net;
using System.Security.Cryptography;

namespace Inferno.Server.Services;

/// <summary>What the relay knows about the address a control packet came from.</summary>
public enum VoicePathState
{
    /// <summary>The session's audio goes to this address.</summary>
    Validated,

    /// <summary>The address has to echo the session's pending challenge first.</summary>
    Challenged
}

/// <summary>
/// Decides where a voice session's audio may be sent.
/// </summary>
/// <remarks>
/// <para>
/// Every packet is authenticated with the session key, but its source address
/// is not: a member able to forge source addresses could send one Keep-Alive
/// "from" a third party and have the relay stream the whole room's audio
/// there (reflection with a large gain: one small packet buys up to 90
/// seconds of every speaker). The relay therefore only sends audio to an
/// address that has proven it receives the relay's packets: a packet from an
/// unknown address is answered with a Pong that carries a random challenge,
/// and the address becomes the session's destination once a Keep-Alive from
/// there echoes it. Such a Pong is never larger than the packet that caused
/// it. There is no other way for an address to become a destination.
/// </para>
/// <para>Only the relay loop calls this class; it needs no locking.</para>
/// </remarks>
public static class VoicePathValidator
{
    /// <summary>
    /// Evaluates a Hello or Keep-Alive from <paramref name="source"/>.
    /// </summary>
    /// <param name="challengeResponse">The challenge the packet echoes, if any.</param>
    public static VoicePathState OnControlPacket(
        VoiceSession session,
        SocketAddress source,
        ulong? challengeResponse)
    {
        if (IsCurrent(session, source))
        {
            return VoicePathState.Validated;
        }

        if (challengeResponse is { } response &&
            session.PendingEndpoint is { } pending &&
            pending.Equals(source) &&
            response == session.PendingChallenge)
        {
            session.Endpoint = Clone(source);
            session.PendingEndpoint = null;
            session.PendingChallenge = 0;
            return VoicePathState.Validated;
        }

        Challenge(session, source);
        return VoicePathState.Challenged;
    }

    /// <summary>True when the session's audio goes to <paramref name="source"/>.</summary>
    public static bool IsCurrent(VoiceSession session, SocketAddress source) =>
        session.Endpoint is { } current && current.Equals(source);

    /// <summary>
    /// Makes <paramref name="source"/> the address that has to answer the
    /// session's challenge. Used for control packets and for audio from an
    /// address that is not the destination (a NAT rebinding, for example).
    /// </summary>
    public static void Challenge(VoiceSession session, SocketAddress source)
    {
        // The same address keeps its challenge: of the three Hellos a client
        // sends at the start, any Pong can be answered.
        if (session.PendingEndpoint is { } pending && pending.Equals(source))
        {
            return;
        }

        session.PendingEndpoint = Clone(source);
        Span<byte> random = stackalloc byte[sizeof(ulong)];
        do
        {
            RandomNumberGenerator.Fill(random);
            session.PendingChallenge = BitConverter.ToUInt64(random);
        }
        while (session.PendingChallenge == 0); // Zero means "no answer" on the wire.
    }

    internal static SocketAddress Clone(SocketAddress source)
    {
        var copy = new SocketAddress(source.Family, source.Size);
        source.Buffer.Span[..source.Size].CopyTo(copy.Buffer.Span);
        return copy;
    }
}

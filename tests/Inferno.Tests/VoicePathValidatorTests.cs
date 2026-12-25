using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Services;
using Xunit;

namespace Inferno.Tests;

public sealed class VoicePathValidatorTests
{
    private static readonly SocketAddress Home = new IPEndPoint(IPAddress.Parse("192.0.2.10"), 40_000).Serialize();
    private static readonly SocketAddress Elsewhere = new IPEndPoint(IPAddress.Parse("198.51.100.5"), 40_001).Serialize();

    [Fact]
    public void An_address_is_challenged_until_it_echoes_the_challenge()
    {
        var session = NewSession();

        Assert.Equal(VoicePathState.Challenged, VoicePathValidator.OnControlPacket(session, Home, null));
        var challenge = session.PendingChallenge;
        Assert.NotEqual(0UL, challenge);
        Assert.Null(session.Endpoint);

        // The same address keeps its challenge; a wrong answer changes nothing.
        Assert.Equal(VoicePathState.Challenged, VoicePathValidator.OnControlPacket(session, Home, challenge + 1));
        Assert.Equal(challenge, session.PendingChallenge);

        Assert.Equal(VoicePathState.Validated, VoicePathValidator.OnControlPacket(session, Home, challenge));
        Assert.Equal(Home, session.Endpoint);
        Assert.Null(session.PendingEndpoint);
    }

    [Fact]
    public void A_validated_address_stays_the_destination_while_another_one_is_only_challenged()
    {
        var session = NewSession();
        VoicePathValidator.OnControlPacket(session, Home, null);
        VoicePathValidator.OnControlPacket(session, Home, session.PendingChallenge);

        Assert.Equal(VoicePathState.Challenged, VoicePathValidator.OnControlPacket(session, Elsewhere, null));
        Assert.Equal(Home, session.Endpoint);
        Assert.True(VoicePathValidator.IsCurrent(session, Home));
        Assert.False(VoicePathValidator.IsCurrent(session, Elsewhere));
        Assert.Equal(VoicePathState.Validated, VoicePathValidator.OnControlPacket(session, Home, null));
    }

    [Fact]
    public void An_answer_only_counts_from_the_address_that_was_challenged()
    {
        var session = NewSession();
        VoicePathValidator.OnControlPacket(session, Home, null);
        var challenge = session.PendingChallenge;

        // Echoing the challenge from somewhere else proves nothing about
        // that other address; it gets a challenge of its own.
        Assert.Equal(VoicePathState.Challenged, VoicePathValidator.OnControlPacket(session, Elsewhere, challenge));
        Assert.Null(session.Endpoint);
        Assert.Equal(Elsewhere, session.PendingEndpoint);
        Assert.NotEqual(challenge, session.PendingChallenge);
    }

    [Fact]
    public void Moving_to_a_new_address_takes_a_fresh_proof_from_there()
    {
        var session = NewSession();
        VoicePathValidator.OnControlPacket(session, Home, null);
        VoicePathValidator.OnControlPacket(session, Home, session.PendingChallenge);

        // Audio from another address (a NAT rebinding) only starts a challenge.
        VoicePathValidator.Challenge(session, Elsewhere);
        Assert.Equal(Home, session.Endpoint);

        Assert.Equal(
            VoicePathState.Validated,
            VoicePathValidator.OnControlPacket(session, Elsewhere, session.PendingChallenge));
        Assert.Equal(Elsewhere, session.Endpoint);
    }

    private static VoiceSession NewSession() =>
        new VoiceSessionManager(NullLogger<VoiceSessionManager>.Instance)
            .CreateReplacing(Guid.NewGuid(), Guid.NewGuid(), "connection", 8)
            .Session;
}

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.SignalR.Client;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Inferno.Shared.Realtime;
using Inferno.Shared.Voice;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Exercises the real UDP voice relay: a ticket is issued over SignalR, then
/// datagrams authenticated with the keys of the session's two directions are
/// exchanged with the relay over an actual socket.
/// </summary>
public sealed class VoiceSignalingTests
{
    [Fact]
    public async Task JoinVoice_issues_a_ticket_that_points_at_the_bound_relay_port()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];

        var boundPort = await factory.WaitForVoiceRelayAsync();

        await using var participant = await VoiceParticipant.JoinAsync(factory, admin.AccessToken, room.Id);

        Assert.Equal(boundPort, participant.Ticket.UdpPort);
        Assert.Equal(room.Id, participant.Ticket.ChannelId);
        Assert.NotEqual(0u, participant.Ticket.Session);
        Assert.Equal(VoiceProtocol.SampleRate, participant.Ticket.SampleRate);
        Assert.Equal(VoiceProtocol.FrameSizeMs, participant.Ticket.FrameSizeMs);
        Assert.Equal(VoiceProtocol.KeySize, participant.Key.Length);
    }

    [Fact]
    public async Task A_hello_packet_is_answered_with_an_authenticated_pong()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];

        await using var participant = await VoiceParticipant.JoinAsync(factory, admin.AccessToken, room.Id);

        await participant.SendControlAsync(VoicePacketType.Hello);
        var received = await participant.ReceiveAsync(TimeSpan.FromSeconds(15));

        Assert.NotNull(received);
        Assert.Equal(VoicePacketType.Pong, received.Value.Header.Type);
        // A Pong names no speaker.
        Assert.Equal(0, received.Value.Header.Speaker);
        // The relay does not know yet that this address receives its
        // packets: the Pong asks for proof instead of confirming the path.
        VoiceProtocol.ReadPongControl(received.Value.Payload, out var validated, out var challenge);
        Assert.False(validated);
        Assert.NotNull(challenge);
    }

    [Fact]
    public async Task A_datagram_sealed_with_a_foreign_key_is_ignored()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];

        await using var participant = await VoiceParticipant.JoinAsync(factory, admin.AccessToken, room.Id);

        // Valid framing, the session's number and a complete control payload,
        // but authenticated with a key the server never handed out: the relay
        // must drop it instead of answering.
        var (forgedKey, _) = VoiceProtocol.DeriveKeys(RandomNumberGenerator.GetBytes(VoiceProtocol.KeySize));
        var forged = VoiceProtocol.SealClientPacket(
            VoicePacketType.Hello,
            participant.Session,
            participant.NextSequence,
            VoiceParticipant.ControlPayload(),
            forgedKey);
        await participant.SendRawAsync(forged);

        Assert.Null(await participant.ReceiveAsync(TimeSpan.FromMilliseconds(750)));

        // The same packet under the session's key is answered: it was the key
        // that counted, and the forgery did not use up the sequence number.
        await participant.SendControlAsync(VoicePacketType.Hello);
        Assert.NotNull(await participant.ReceiveAsync(TimeSpan.FromSeconds(15)));
    }

    [Fact]
    public async Task A_replayed_datagram_is_dropped_by_the_replay_window()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];

        await using var participant = await VoiceParticipant.JoinAsync(factory, admin.AccessToken, room.Id);

        var hello = participant.SealControl(VoicePacketType.Hello);
        await participant.SendRawAsync(hello);
        Assert.NotNull(await participant.ReceiveAsync(TimeSpan.FromSeconds(15)));

        // Same bytes, same sequence: already seen, so no second pong.
        await participant.SendRawAsync(hello);
        Assert.Null(await participant.ReceiveAsync(TimeSpan.FromMilliseconds(750)));

        // A fresh sequence on the same session still works, proving the drop
        // was the replay window and not a dead session.
        await participant.SendControlAsync(VoicePacketType.KeepAlive);
        var pong = await participant.ReceiveAsync(TimeSpan.FromSeconds(15));
        Assert.NotNull(pong);
        Assert.Equal(VoicePacketType.Pong, pong.Value.Header.Type);
    }

    [Fact]
    public async Task A_relay_packet_reflected_back_from_another_address_is_ignored()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];

        await using var participant = await VoiceParticipant.JoinAsync(factory, admin.AccessToken, room.Id);
        await participant.SendControlAsync(VoicePacketType.Hello);
        var capturedPong = await participant.ReceiveDatagramAsync(TimeSpan.FromSeconds(15));
        Assert.NotNull(capturedPong);
        // Genuine, under the key of the relay's direction; under the key of
        // the client's direction it is no packet of this session.
        Assert.Equal(VoicePacketType.Pong, participant.Open(capturedPong).Header.Type);
        Assert.False(VoiceProtocol.TryOpenClientPacket(capturedPong, participant.ClientToRelayKey, out _, out _));

        // An on-path observer replays the relay's own (validly sealed) Pong to
        // the relay from its own address. Accepted as the client's packet, it
        // would move the downlink to the attacker and burn sequence numbers.
        using var attacker = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var relay = new IPEndPoint(IPAddress.Loopback, participant.Ticket.UdpPort);
        await attacker.SendAsync(capturedPong, relay);

        // What a relay packet the relay read as one of this session's own
        // would be: the client's layout and the session's number, under the
        // relay's key of this session. Only the keys of the two directions
        // tell it apart. Its number lies far ahead: had it counted, the
        // replay window would refuse the client's next packet.
        await attacker.SendAsync(
            VoiceProtocol.SealClientPacket(
                VoicePacketType.KeepAlive,
                participant.Session,
                participant.NextSequence + 1_000,
                VoiceParticipant.ControlPayload(),
                participant.RelayToClientKey),
            relay);

        await participant.SendControlAsync(VoicePacketType.KeepAlive);
        var pong = await participant.ReceiveAsync(TimeSpan.FromSeconds(15));
        Assert.NotNull(pong);
        Assert.Equal(VoicePacketType.Pong, pong.Value.Header.Type);

        using var nothing = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await attacker.ReceiveAsync(nothing.Token));
    }

    [Fact]
    public async Task Audio_is_relayed_between_two_participants()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "squire");

        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];

        await using var speaker = await VoiceParticipant.JoinAsync(factory, admin.AccessToken, room.Id);
        await using var listener = await VoiceParticipant.JoinAsync(factory, member.AccessToken, room.Id);

        // The relay sends audio to the address that answered its challenge,
        // so both connect on the socket they later listen on.
        await speaker.ConnectAsync();
        await listener.ConnectAsync();

        // An end-to-end frame as a client seals it: under the speaker's key
        // of an epoch both hold, with the datagram's number as its nonce.
        var epoch = Guid.NewGuid();
        var epochKey = RandomNumberGenerator.GetBytes(32);
        var opus = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var sequence = speaker.NextSequence;
        using var speakerCipher = VoiceE2eeCrypto.CreateFrameCipher(epochKey, room.Id, epoch, admin.User.Id);
        var frame = VoiceE2eeCrypto.EncryptFrame(speakerCipher, room.Id, epoch, admin.User.Id, sequence, opus);
        await speaker.SendAsync(VoicePacketType.Audio, frame);
        Assert.Equal(sequence, speaker.LastSentSequence);

        var relayed = await listener.ReceiveAsync(TimeSpan.FromSeconds(15));
        Assert.NotNull(relayed);
        var (header, payload) = relayed.Value;
        Assert.Equal(VoicePacketType.Audio, header.Type);
        // The frame as the speaker sent it (the relay cannot open it), its
        // number, and the speaker's control packets so far: the Hello and
        // the answer to the challenge.
        Assert.Equal(frame, payload);
        Assert.Equal(sequence, header.Sequence);
        Assert.Equal(2, header.ControlCount);

        // The speaker by its number in the room, as the server lists members.
        var peers = await listener.GetPeersAsync();
        var named = Assert.Single(peers, peer => peer.Index == header.Speaker);
        Assert.Equal(admin.User.Id, named.UserId);

        // So the listener knows whose key opens the frame.
        using var listenerCipher = VoiceE2eeCrypto.CreateFrameCipher(epochKey, room.Id, epoch, named.UserId);
        var plaintext = new byte[VoiceE2eeCrypto.MaxFrameOpusSize];
        Assert.True(VoiceE2eeCrypto.TryDecryptFrame(
            payload, listenerCipher, room.Id, epoch, named.UserId, header.Sequence, plaintext, out var length));
        Assert.Equal(opus, plaintext[..length]);
    }

    [Fact]
    public async Task Relayed_audio_tells_listeners_how_many_control_packets_the_sender_sent()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "listener");

        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];

        await using var speaker = await VoiceParticipant.JoinAsync(factory, admin.AccessToken, room.Id);
        await using var listener = await VoiceParticipant.JoinAsync(factory, member.AccessToken, room.Id);
        await speaker.ConnectAsync();
        await listener.ConnectAsync();

        // Audio, then a keep-alive that takes the next sequence number, then
        // audio again: the listener sees a gap of one that is no loss.
        await speaker.SendAsync(VoicePacketType.Audio, new byte[] { 1, 2, 3 });
        var first = await listener.ReceiveAsync(TimeSpan.FromSeconds(15));
        await speaker.SendControlAsync(VoicePacketType.KeepAlive);
        Assert.NotNull(await speaker.ReceiveAsync(TimeSpan.FromSeconds(15)));
        await speaker.SendAsync(VoicePacketType.Audio, new byte[] { 4, 5, 6 });
        var second = await listener.ReceiveAsync(TimeSpan.FromSeconds(15));

        Assert.NotNull(first);
        Assert.NotNull(second);
        var firstHeader = first.Value.Header;
        var secondHeader = second.Value.Header;
        Assert.Equal(1, secondHeader.Sequence - firstHeader.Sequence - 1);
        Assert.Equal(1, (secondHeader.ControlCount - firstHeader.ControlCount) & 0xFF);

        var counter = new VoiceLossCounter();
        var sender = admin.User.Id;
        Assert.Equal(0, counter.Register(sender, firstHeader.Sequence, firstHeader.ControlCount));
        Assert.Equal(0, counter.Register(sender, secondHeader.Sequence, secondHeader.ControlCount));
    }
}

/// <summary>
/// One voice participant: an authenticated hub connection plus the UDP socket
/// that carries its media. Both stay open for the lifetime of the test.
/// </summary>
internal sealed class VoiceParticipant : IAsyncDisposable
{
    private readonly HubParticipant _hub;
    private readonly UdpClient _socket;
    private readonly IPEndPoint _relay;
    private long _sequence;

    private VoiceParticipant(HubParticipant hub, UdpClient socket, VoiceTicketDto ticket, byte[] key)
    {
        _hub = hub;
        _socket = socket;
        Ticket = ticket;
        Key = key;
        (ClientToRelayKey, RelayToClientKey) = VoiceProtocol.DeriveKeys(key);
        _relay = new IPEndPoint(IPAddress.Loopback, ticket.UdpPort);
    }

    public VoiceTicketDto Ticket { get; }

    /// <summary>The session's number, carried by every datagram to the relay.</summary>
    public uint Session => Ticket.Session;

    /// <summary>The session key of the ticket.</summary>
    public byte[] Key { get; }

    /// <summary>The MAC key of what this participant sends to the relay.</summary>
    public byte[] ClientToRelayKey { get; }

    /// <summary>The MAC key of what the relay sends to this participant.</summary>
    public byte[] RelayToClientKey { get; }

    /// <summary>Sequence number used by the most recent <see cref="Seal"/>.</summary>
    public long LastSentSequence { get; private set; }

    /// <summary>The sequence number the next <see cref="Seal"/> uses (also the nonce of the end-to-end frame it carries).</summary>
    public long NextSequence => _sequence;

    /// <summary>The socket's local address, as the relay sees it.</summary>
    public IPEndPoint LocalEndPoint => (IPEndPoint)_socket.Client.LocalEndPoint!;

    public static async Task<VoiceParticipant> JoinAsync(
        InfernoServerFactory factory,
        string accessToken,
        Guid channelId)
    {
        // The relay binds its socket in a hosted service, so the ticket only
        // carries a usable port once that has happened.
        await factory.WaitForVoiceRelayAsync();

        var hub = new HubParticipant(factory, accessToken);
        await hub.StartAsync();

        var ticket = await hub.InvokeAsync<VoiceTicketDto>(
            RealtimeNames.HubMethods.JoinVoice,
            channelId);

        if (ticket.UdpPort == 0)
        {
            throw new InvalidOperationException("The voice ticket did not carry a bound relay port.");
        }

        if (ticket.Session == 0)
        {
            throw new InvalidOperationException("The voice ticket carried no session number.");
        }

        if (!VoiceProtocol.TryDecodeKey(ticket.Key, out var key))
        {
            throw new InvalidOperationException("The voice ticket carried an unusable key.");
        }

        var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return new VoiceParticipant(hub, socket, ticket, key);
    }

    /// <summary>The payload of a Hello or Keep-Alive as a current client writes it.</summary>
    public static byte[] ControlPayload(ulong? challengeResponse = null)
    {
        var control = new byte[VoiceProtocol.MaxControlPayloadSize];
        var length = VoiceProtocol.WriteClientControl(control, challengeResponse);
        return control[..length];
    }

    /// <summary>The members of the voice room as the server lists them, with their numbers.</summary>
    public Task<VoicePeerDto[]> GetPeersAsync() =>
        _hub.InvokeAsync<VoicePeerDto[]>(RealtimeNames.HubMethods.GetVoicePeers, Ticket.ChannelId);

    /// <summary>
    /// Seals a datagram and consumes the next sequence number without sending
    /// it, so a test can replay the exact same bytes afterwards.
    /// </summary>
    public byte[] Seal(VoicePacketType type, ReadOnlyMemory<byte> payload)
    {
        LastSentSequence = _sequence++;
        return VoiceProtocol.SealClientPacket(type, Session, LastSentSequence, payload.Span, ClientToRelayKey);
    }

    /// <summary>
    /// Sends a datagram. An audio payload is what a client sends, the
    /// end-to-end frame (or any bytes): the relay hands it on unchanged.
    /// </summary>
    public Task SendAsync(VoicePacketType type, ReadOnlyMemory<byte> payload) =>
        SendRawAsync(Seal(type, payload));

    public Task SendRawAsync(byte[] datagram) => _socket.SendAsync(datagram, _relay).AsTask();

    /// <summary>
    /// Seals a Hello or Keep-Alive the way a current client does: with the
    /// capability byte and, optionally, the answer to a path challenge.
    /// </summary>
    public byte[] SealControl(VoicePacketType type, ulong? challengeResponse = null) =>
        Seal(type, ControlPayload(challengeResponse));

    public Task SendControlAsync(VoicePacketType type, ulong? challengeResponse = null) =>
        SendRawAsync(SealControl(type, challengeResponse));

    /// <summary>
    /// The handshake of a current client: Hello, the relay's challenge, the
    /// answer, and the Pong that confirms the path. Afterwards the relay
    /// sends this session's audio to this socket.
    /// </summary>
    public async Task ConnectAsync()
    {
        await SendControlAsync(VoicePacketType.Hello);
        var challenged = await ReceiveAsync(TimeSpan.FromSeconds(15))
                         ?? throw new InvalidOperationException("The relay did not answer the Hello.");
        VoiceProtocol.ReadPongControl(challenged.Payload, out _, out var challenge);
        if (challenge is null)
        {
            throw new InvalidOperationException("The relay's Pong carried no path challenge.");
        }

        await SendControlAsync(VoicePacketType.KeepAlive, challenge);
        var confirmed = await ReceiveAsync(TimeSpan.FromSeconds(15))
                        ?? throw new InvalidOperationException("The relay did not answer the challenge response.");
        VoiceProtocol.ReadPongControl(confirmed.Payload, out var validated, out _);
        if (!validated)
        {
            throw new InvalidOperationException("The relay did not confirm the path.");
        }
    }

    /// <summary>Opens a datagram the relay sent for this session to any socket.</summary>
    public (VoiceRelayHeader Header, byte[] Payload) Open(byte[] datagram)
    {
        if (!VoiceProtocol.TryOpenRelayPacket(datagram, RelayToClientKey, out var header, out var payload))
        {
            throw new InvalidOperationException("The relay sent a datagram that did not authenticate.");
        }

        return (header, payload.ToArray());
    }

    /// <summary>Returns the raw datagram as sent by the relay, or null on timeout.</summary>
    public async Task<byte[]?> ReceiveDatagramAsync(TimeSpan timeout)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        try
        {
            return (await _socket.ReceiveAsync(cancellation.Token)).Buffer;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Returns the authenticated header and payload, or null on timeout.</summary>
    public async Task<(VoiceRelayHeader Header, byte[] Payload)?> ReceiveAsync(TimeSpan timeout)
    {
        var datagram = await ReceiveDatagramAsync(timeout);
        if (datagram is null)
        {
            return null;
        }

        return Open(datagram);
    }

    public async ValueTask DisposeAsync()
    {
        _socket.Dispose();
        await _hub.DisposeAsync();
    }
}

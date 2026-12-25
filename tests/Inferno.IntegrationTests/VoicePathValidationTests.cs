using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Voice;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// The relay only sends audio to an address that has proven it receives the
/// relay's packets. Otherwise a member able to forge source addresses could
/// point the audio of a whole room at a third party.
/// </summary>
public sealed class VoicePathValidationTests
{
    private static readonly TimeSpan Arrives = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StaysAway = TimeSpan.FromMilliseconds(600);

    [Fact]
    public async Task Audio_only_reaches_an_address_that_answered_the_challenge()
    {
        await using var room = await VoiceRoom.CreateAsync();
        await room.Speaker.ConnectAsync();

        // The listener says hello but does not answer the challenge.
        await room.Listener.SendControlAsync(VoicePacketType.Hello);
        var challenged = await room.Listener.ReceiveAsync(Arrives);
        Assert.NotNull(challenged);
        VoiceProtocol.ReadPongControl(challenged.Value.Payload, out var validated, out var challenge);
        Assert.False(validated);
        Assert.NotNull(challenge);

        await room.Speaker.SendAsync(VoicePacketType.Audio, new byte[] { 1, 2, 3 });
        Assert.Null(await room.Listener.ReceiveAsync(StaysAway));

        // With the answer, the path is confirmed and audio flows.
        await room.Listener.SendControlAsync(VoicePacketType.KeepAlive, challenge);
        var confirmed = await room.Listener.ReceiveAsync(Arrives);
        Assert.NotNull(confirmed);
        VoiceProtocol.ReadPongControl(confirmed.Value.Payload, out validated, out _);
        Assert.True(validated);

        await room.Speaker.SendAsync(VoicePacketType.Audio, new byte[] { 4, 5, 6 });
        var audio = await room.Listener.ReceiveAsync(Arrives);
        Assert.NotNull(audio);
        Assert.Equal(VoicePacketType.Audio, audio.Value.Header.Type);
    }

    [Fact]
    public async Task A_packet_from_another_address_does_not_redirect_the_audio()
    {
        await using var room = await VoiceRoom.CreateAsync();
        await room.Speaker.ConnectAsync();
        await room.Listener.ConnectAsync();

        // The listener's own session, sent from a different address: what a
        // member forging a victim's source address would do.
        using var elsewhere = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var forged = room.Listener.SealControl(VoicePacketType.KeepAlive);
        await elsewhere.SendAsync(forged, room.Relay);

        // The other address gets a challenge, never larger than the packet
        // that caused it (no amplification: 27 bytes for 28), and nothing else.
        var answer = await ReceiveAsync(elsewhere, Arrives);
        Assert.NotNull(answer);
        Assert.True(answer.Length <= forged.Length);
        Assert.Equal(27, answer.Length);
        Assert.Equal(28, forged.Length);
        var pong = room.Listener.Open(answer);
        VoiceProtocol.ReadPongControl(pong.Payload, out var validated, out var challenge);
        Assert.False(validated);
        Assert.NotNull(challenge);

        await room.Speaker.SendAsync(VoicePacketType.Audio, new byte[] { 1, 2, 3 });
        var audio = await room.Listener.ReceiveAsync(Arrives);
        Assert.NotNull(audio);
        Assert.Equal(VoicePacketType.Audio, audio.Value.Header.Type);
        Assert.Null(await ReceiveAsync(elsewhere, StaysAway));
    }

    [Fact]
    public async Task Answering_the_challenge_from_a_new_address_moves_the_audio_there()
    {
        await using var room = await VoiceRoom.CreateAsync();
        await room.Speaker.ConnectAsync();
        await room.Listener.ConnectAsync();

        // A NAT rebinding or a network change: the same session continues
        // from a new address and proves that it receives there.
        using var moved = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await moved.SendAsync(room.Listener.SealControl(VoicePacketType.KeepAlive), room.Relay);
        var challengePong = await ReceiveAsync(moved, Arrives);
        Assert.NotNull(challengePong);
        VoiceProtocol.ReadPongControl(room.Listener.Open(challengePong).Payload, out _, out var challenge);
        Assert.NotNull(challenge);

        await moved.SendAsync(room.Listener.SealControl(VoicePacketType.KeepAlive, challenge), room.Relay);
        var confirmed = await ReceiveAsync(moved, Arrives);
        Assert.NotNull(confirmed);
        VoiceProtocol.ReadPongControl(room.Listener.Open(confirmed).Payload, out var validated, out _);
        Assert.True(validated);

        await room.Speaker.SendAsync(VoicePacketType.Audio, new byte[] { 7, 8, 9 });
        var audio = await ReceiveAsync(moved, Arrives);
        Assert.NotNull(audio);
        Assert.Equal(VoicePacketType.Audio, room.Listener.Open(audio).Header.Type);
        Assert.Null(await room.Listener.ReceiveAsync(StaysAway));
    }

    [Fact]
    public async Task Audio_from_a_new_address_is_relayed_and_asks_that_address_for_proof()
    {
        await using var room = await VoiceRoom.CreateAsync();
        await room.Speaker.ConnectAsync();
        await room.Listener.ConnectAsync();

        // The speaker's address changed mid-sentence: the frame is
        // authenticated by the session key and still reaches the listener,
        // and the new address is challenged right away instead of with the
        // next keep-alive.
        using var moved = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await moved.SendAsync(
            room.Speaker.Seal(VoicePacketType.Audio, new byte[40]),
            room.Relay);

        var relayed = await room.Listener.ReceiveAsync(Arrives);
        Assert.NotNull(relayed);
        Assert.Equal(VoicePacketType.Audio, relayed.Value.Header.Type);

        var challengePong = await ReceiveAsync(moved, Arrives);
        Assert.NotNull(challengePong);
        VoiceProtocol.ReadPongControl(room.Speaker.Open(challengePong).Payload, out var validated, out var challenge);
        Assert.False(validated);
        Assert.NotNull(challenge);
    }

    [Fact]
    public async Task A_client_that_does_not_take_part_in_path_validation_is_not_served()
    {
        await using var room = await VoiceRoom.CreateAsync();
        await room.Speaker.ConnectAsync();

        // An empty Hello, as clients before path validation sent it: no
        // Pong, so that client sees the connection fail.
        await room.Listener.SendAsync(VoicePacketType.Hello, ReadOnlyMemory<byte>.Empty);
        Assert.Null(await room.Listener.ReceiveAsync(StaysAway));

        await room.Speaker.SendAsync(VoicePacketType.Audio, new byte[] { 1, 2, 3 });
        Assert.Null(await room.Listener.ReceiveAsync(StaysAway));

        // One direction only would let the room hear someone who hears nothing.
        await room.Listener.SendAsync(VoicePacketType.Audio, new byte[] { 4, 5, 6 });
        Assert.Null(await room.Speaker.ReceiveAsync(StaysAway));
    }

    [Fact]
    public async Task The_administration_sees_what_the_relay_relayed_and_refused()
    {
        await using var room = await VoiceRoom.CreateAsync();
        await room.Speaker.ConnectAsync();
        await room.Listener.ConnectAsync();

        await room.Speaker.SendAsync(VoicePacketType.Audio, new byte[] { 1, 2, 3 });
        Assert.NotNull(await room.Listener.ReceiveAsync(Arrives));

        // Not a voice packet at all.
        using var stranger = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await stranger.SendAsync(new byte[] { 1, 2, 3, 4 }, room.Relay);

        using var admin = room.Factory.CreateClientWithToken(room.Admin.AccessToken);
        VoiceRelayStatsDto? relay = null;
        for (var attempt = 0; attempt < 40 && relay is not { PacketsDropped: >= 1 }; attempt++)
        {
            // The relay handles the datagram on its own loop.
            await Task.Delay(100);
            relay = (await GetStatsAsync(admin, "/api/admin/stats")).VoiceRelay;
        }

        Assert.NotNull(relay);
        Assert.True(relay.PacketsDropped >= 1);
        Assert.Equal(1, relay.PacketsRelayed);
        Assert.True(relay.BytesRelayed > 0);
        // Both members' handshakes and the one frame.
        Assert.True(relay.PacketsReceived >= 5);
        Assert.True(relay.BytesReceived > relay.BytesRelayed);

        // The administration window asks the moderation endpoint: the same
        // figures for an administrator, none for a moderator.
        var forAdmin = await GetStatsAsync(admin, "/api/moderation/stats");
        Assert.NotNull(forAdmin.VoiceRelay);
        Assert.Equal(2, forAdmin.VoiceSessions);

        using (var promote = await admin.PatchAsJsonAsync(
                   $"/api/admin/users/{room.Member.User.Id}/role",
                   new SetRoleRequest(InfernoRoles.Moderator)))
        {
            promote.EnsureSuccessStatusCode();
        }

        using var moderator = room.Factory.CreateClientWithToken(room.Member.AccessToken);
        var forModerator = await GetStatsAsync(moderator, "/api/moderation/stats");
        Assert.Null(forModerator.VoiceRelay);
        Assert.Equal(2, forModerator.VoiceSessions);
        using var refused = await moderator.GetAsync("/api/admin/stats");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    private static async Task<ServerStatsDto> GetStatsAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        response.EnsureSuccessStatusCode();
        return await InfernoServerFactory.ReadJsonAsync<ServerStatsDto>(response);
    }

    private static async Task<byte[]?> ReceiveAsync(UdpClient socket, TimeSpan timeout)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        try
        {
            return (await socket.ReceiveAsync(cancellation.Token)).Buffer;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>A server with two members in the voice of the first room.</summary>
    private sealed class VoiceRoom : IAsyncDisposable
    {
        private readonly InfernoServerFactory _factory;

        private VoiceRoom(
            InfernoServerFactory factory,
            AuthResponse admin,
            AuthResponse member,
            VoiceParticipant speaker,
            VoiceParticipant listener)
        {
            _factory = factory;
            Admin = admin;
            Member = member;
            Speaker = speaker;
            Listener = listener;
            Relay = new IPEndPoint(IPAddress.Loopback, speaker.Ticket.UdpPort);
        }

        public InfernoServerFactory Factory => _factory;

        /// <summary>The account of <see cref="Speaker"/>.</summary>
        public AuthResponse Admin { get; }

        /// <summary>The account of <see cref="Listener"/>.</summary>
        public AuthResponse Member { get; }

        public VoiceParticipant Speaker { get; }
        public VoiceParticipant Listener { get; }
        public IPEndPoint Relay { get; }

        public static async Task<VoiceRoom> CreateAsync()
        {
            var factory = new InfernoServerFactory();
            try
            {
                var admin = await factory.RegisterFirstAdminAsync();
                var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "listener");
                using var client = factory.CreateClientWithToken(admin.AccessToken);
                var room = (await TestHttp.GetChannelsAsync(client))[0];
                var speaker = await VoiceParticipant.JoinAsync(factory, admin.AccessToken, room.Id);
                var listener = await VoiceParticipant.JoinAsync(factory, member.AccessToken, room.Id);
                return new VoiceRoom(factory, admin, member, speaker, listener);
            }
            catch
            {
                await factory.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Speaker.DisposeAsync();
            await Listener.DisposeAsync();
            await _factory.DisposeAsync();
        }
    }
}

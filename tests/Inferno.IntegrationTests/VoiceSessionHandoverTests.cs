using System.Net.Http.Json;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// One account in voice on two devices: the newer join wins, and the older
/// device is told so instead of finding out from its lost session and
/// rejoining (which made both devices take the session from each other in
/// turn, forever).
/// </summary>
public sealed class VoiceSessionHandoverTests
{
    [Fact]
    public async Task A_join_on_another_device_tells_the_first_device_to_stop()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var rooms = await TestHttp.GetChannelsAsync(client);
        await factory.WaitForVoiceRelayAsync();

        await using var desktop = new HubParticipant(factory, admin.AccessToken);
        await using var laptop = new HubParticipant(factory, admin.AccessToken);
        var replaced = desktop.Expect<VoiceSessionReplacedDto>(RealtimeNames.ClientEvents.VoiceSessionReplaced);
        var laptopReplaced = laptop.Expect<VoiceSessionReplacedDto>(RealtimeNames.ClientEvents.VoiceSessionReplaced);
        await desktop.StartAsync();
        await laptop.StartAsync();

        await desktop.InvokeAsync<VoiceTicketDto>(RealtimeNames.HubMethods.JoinVoice, rooms[0].Id);
        await laptop.InvokeAsync<VoiceTicketDto>(RealtimeNames.HubMethods.JoinVoice, rooms[1].Id);

        var notice = await replaced.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(rooms[0].Id, notice.ChannelId);
        Assert.False(laptopReplaced.Task.IsCompleted);

        // The old device leaving (late, or as part of stopping) must not end
        // the session the new device holds.
        await desktop.SendAsync(RealtimeNames.HubMethods.LeaveVoice);
        var peers = await laptop.InvokeAsync<VoicePeerDto[]>(RealtimeNames.HubMethods.GetVoicePeers, rooms[1].Id);
        Assert.Contains(peers, peer => peer.UserId == admin.User.Id);
    }

    [Fact]
    public async Task A_key_request_carries_its_nonce_to_the_others_in_the_room()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "member");
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];
        await factory.WaitForVoiceRelayAsync();

        await using var leader = new HubParticipant(factory, admin.AccessToken);
        await using var joiner = new HubParticipant(factory, member.AccessToken);
        var nonce = Inferno.Shared.Crypto.VoiceE2eeCrypto.NewRequestNonce();
        var request = leader.Expect<VoiceKeyRequestedDto>(
            RealtimeNames.ClientEvents.VoiceKeyRequested,
            message => message.Nonce == nonce);
        await leader.StartAsync();
        await joiner.StartAsync();
        await leader.InvokeAsync<VoiceTicketDto>(RealtimeNames.HubMethods.JoinVoice, room.Id);
        await joiner.InvokeAsync<VoiceTicketDto>(RealtimeNames.HubMethods.JoinVoice, room.Id);

        await joiner.SendAsync(RealtimeNames.HubMethods.RequestVoiceKey, room.Id, nonce);

        var forwarded = await request.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(room.Id, forwarded.ChannelId);
        Assert.Equal(member.User.Id, forwarded.RequesterUserId);

        // Anything but 16 bytes of lowercase hex is refused, and nothing is
        // forwarded for it.
        var bogus = await Assert.ThrowsAsync<Microsoft.AspNetCore.SignalR.HubException>(() =>
            joiner.SendAsync(RealtimeNames.HubMethods.RequestVoiceKey, room.Id, "<script>"));
        Assert.Contains("voice_key_invalid", bogus.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rejoining_on_the_same_connection_is_no_handover()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];
        await factory.WaitForVoiceRelayAsync();

        await using var hub = new HubParticipant(factory, admin.AccessToken);
        var replaced = hub.Expect<VoiceSessionReplacedDto>(RealtimeNames.ClientEvents.VoiceSessionReplaced);
        await hub.StartAsync();

        await hub.InvokeAsync<VoiceTicketDto>(RealtimeNames.HubMethods.JoinVoice, room.Id);
        await hub.InvokeAsync<VoiceTicketDto>(RealtimeNames.HubMethods.JoinVoice, room.Id);
        await Task.Delay(TimeSpan.FromMilliseconds(500));

        Assert.False(replaced.Task.IsCompleted);
    }
}

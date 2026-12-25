using Microsoft.AspNetCore.Http.Connections;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;
using Xunit;

namespace Inferno.IntegrationTests;

public sealed class PrivateRoomPresenceTests
{
    [Fact]
    public async Task Only_members_learn_who_is_in_a_private_voice_room()
    {
        await using var factory = new InfernoServerFactory();
        var owner = await factory.RegisterFirstAdminAsync();
        var outsider = await factory.RegisterInvitedUserAsync(owner.AccessToken, "outsider");
        await factory.WaitForVoiceRelayAsync();

        using var ownerClient = factory.CreateClientWithToken(owner.AccessToken);
        var (room, _) = await TestRooms.CreateAsync(ownerClient, owner, "bunker", "geheim");

        await using var ownerHub = new HubParticipant(factory, owner.AccessToken, HttpTransportType.WebSockets);
        var ownerSees = ownerHub.Expect<PresenceUserDto>(
            RealtimeNames.ClientEvents.PresenceChanged,
            state => state.Id == owner.User.Id && state.VoiceChannelId is not null);
        await ownerHub.StartAsync();

        await using var outsiderHub = new HubParticipant(factory, outsider.AccessToken, HttpTransportType.WebSockets);
        var outsiderSees = outsiderHub.Expect<PresenceUserDto>(
            RealtimeNames.ClientEvents.PresenceChanged,
            state => state.Id == owner.User.Id);
        var outsiderReady = outsiderHub.Expect<PresenceSnapshotDto>(RealtimeNames.ClientEvents.PresenceSnapshot);
        await outsiderHub.StartAsync();

        // The snapshot comes once the server counts the connection among
        // those it tells about changes; joining before could slip past it.
        await outsiderReady.Task.WaitAsync(TimeSpan.FromSeconds(15));

        await ownerHub.InvokeAsync<VoiceTicketDto>(RealtimeNames.HubMethods.JoinVoice, room.Id);

        var memberView = await ownerSees.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(room.Id, memberView.VoiceChannelId);

        var outsiderView = await outsiderSees.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Null(outsiderView.VoiceChannelId);

        // A client that connects later gets a snapshot with the same redaction.
        await using var lateHub = new HubParticipant(factory, outsider.AccessToken, HttpTransportType.WebSockets);
        var snapshot = lateHub.Expect<PresenceSnapshotDto>(RealtimeNames.ClientEvents.PresenceSnapshot);
        await lateHub.StartAsync();
        var ownerInSnapshot = Assert.Single(
            (await snapshot.Task.WaitAsync(TimeSpan.FromSeconds(15))).Users,
            user => user.Id == owner.User.Id);
        Assert.Null(ownerInSnapshot.VoiceChannelId);
    }
}

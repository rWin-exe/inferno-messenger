using System.Net.Http.Json;
using Microsoft.AspNetCore.Http.Connections;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;
using Xunit;

namespace Inferno.IntegrationTests;

public sealed class PresenceFlowTests
{
    [Fact]
    public async Task A_new_display_name_reaches_other_online_members()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "renamer");

        // The renaming user must be online, otherwise there is no presence to update.
        await using var memberHub = new HubParticipant(factory, member.AccessToken, HttpTransportType.WebSockets);
        await memberHub.StartAsync();

        await using var observer = new HubParticipant(factory, admin.AccessToken, HttpTransportType.WebSockets);
        var renamed = observer.Expect<PresenceUserDto>(
            RealtimeNames.ClientEvents.PresenceChanged,
            state => state.Id == member.User.Id && state.DisplayName == "Renamed");
        await observer.StartAsync();

        // Only the name changes; the status text stays as it was.
        using var memberClient = factory.CreateClientWithToken(member.AccessToken);
        using var response = await memberClient.PatchAsJsonAsync(
            "/api/me",
            new UpdateProfileRequest("Renamed", member.User.Status));
        response.EnsureSuccessStatusCode();

        var state = await renamed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Renamed", state.DisplayName);
    }
}

/// <summary>
/// Every call is encrypted. A member whose client holds no key hears nothing
/// and cannot be heard; the room learns that from the presence, so nobody
/// goes silent unnoticed.
/// </summary>
public sealed class VoiceKeyPresenceTests
{
    [Fact]
    public async Task The_room_sees_who_has_no_key_of_the_call()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "listener");
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];

        await using var observer = new HubParticipant(factory, admin.AccessToken, HttpTransportType.WebSockets);
        var joinedWithoutKey = observer.Expect<PresenceUserDto>(
            RealtimeNames.ClientEvents.PresenceChanged,
            state => state.Id == member.User.Id && state.VoiceChannelId == room.Id && state.VoiceKeyMissing);
        var gotKey = observer.Expect<PresenceUserDto>(
            RealtimeNames.ClientEvents.PresenceChanged,
            state => state.Id == member.User.Id && state.VoiceChannelId == room.Id && !state.VoiceKeyMissing);
        await observer.StartAsync();

        await using var memberHub = new HubParticipant(factory, member.AccessToken, HttpTransportType.WebSockets);
        await memberHub.StartAsync();
        await memberHub.InvokeAsync<VoiceTicketDto>(RealtimeNames.HubMethods.JoinVoice, room.Id);

        // Nobody holds the key of a call on joining.
        Assert.True((await joinedWithoutKey.Task.WaitAsync(TimeSpan.FromSeconds(10))).VoiceKeyMissing);

        await memberHub.SendAsync(RealtimeNames.HubMethods.UpdateVoiceState, false, false, false);
        var state = await gotKey.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(state.SelfMuted);

        // Losing it again is told as well.
        var lostKey = observer.Expect<PresenceUserDto>(
            RealtimeNames.ClientEvents.PresenceChanged,
            presence => presence.Id == member.User.Id && presence.VoiceKeyMissing);
        await memberHub.SendAsync(RealtimeNames.HubMethods.UpdateVoiceState, true, false, true);
        var lost = await lostKey.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(lost.SelfMuted);
    }
}

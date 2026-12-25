using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Who hears about what over the realtime connection, and how often a member
/// may send.
/// </summary>
public sealed class RealtimeHardeningTests
{
    private static readonly TimeSpan Arrives = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StaysAway = TimeSpan.FromMilliseconds(700);

    [Fact]
    public async Task Sockets_that_never_send_the_handshake_are_limited_per_account()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "member");
        var gate = factory.Services.GetRequiredService<Inferno.Server.Security.HubConnectionGate>();
        var hubUri = new UriBuilder(factory.Server.BaseAddress) { Scheme = "ws", Path = RealtimeNames.HubPath }.Uri;
        async Task<System.Net.WebSockets.WebSocket> OpenSilentAsync(string token)
        {
            // A WebSocket straight to the hub (no negotiation) that never
            // sends the SignalR handshake.
            var client = factory.Server.CreateWebSocketClient();
            client.ConfigureRequest = request =>
            {
                request.Headers.Authorization = $"Bearer {token}";
                request.Headers[Inferno.Shared.InfernoInfo.ProtocolHeader] = InfernoServerFactory.ProtocolValue;
            };
            return await client.ConnectAsync(hubUri, CancellationToken.None);
        }

        var silent = new List<System.Net.WebSockets.WebSocket>();
        for (var index = 0; index < gate.LimitPerUser; index++)
        {
            silent.Add(await OpenSilentAsync(member.AccessToken));
        }

        // One more is refused before it is accepted as a WebSocket.
        await Assert.ThrowsAnyAsync<Exception>(() => OpenSilentAsync(member.AccessToken));
        Assert.Equal(gate.LimitPerUser, gate.OpenFor(member.User.Id));

        // Other accounts are not affected.
        await using (var adminHub = new HubParticipant(factory, admin.AccessToken))
        {
            await adminHub.StartAsync();
            Assert.Equal(Microsoft.AspNetCore.SignalR.Client.HubConnectionState.Connected, adminHub.State);
        }

        // Closing one makes room again.
        silent[0].Abort();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (gate.OpenFor(member.User.Id) >= gate.LimitPerUser && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        await using var memberHub = new HubParticipant(factory, member.AccessToken);
        await memberHub.StartAsync();
        Assert.Equal(Microsoft.AspNetCore.SignalR.Client.HubConnectionState.Connected, memberHub.State);

        foreach (var socket in silent)
        {
            socket.Abort();
            socket.Dispose();
        }
    }

    [Fact]
    public async Task A_muted_members_typing_reaches_nobody()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "member");
        using var adminClient = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(adminClient))[0];

        await using var adminHub = new HubParticipant(factory, admin.AccessToken);
        await using var memberHub = new HubParticipant(factory, member.AccessToken);
        await adminHub.StartAsync();
        await memberHub.StartAsync();

        // Not muted: the room sees the member typing.
        var heard = adminHub.Expect<TypingDto>(RealtimeNames.ClientEvents.Typing, typing => typing.UserId == member.User.Id);
        await memberHub.SendAsync(RealtimeNames.HubMethods.StartTyping, room.Id);
        await heard.Task.WaitAsync(Arrives);

        using var mute = await adminClient.PostAsJsonAsync(
            $"/api/moderation/users/{member.User.Id}/mute",
            new ModerationActionRequest("quiet", 30));
        Assert.Equal(HttpStatusCode.OK, mute.StatusCode);

        // A mute silences everything the others get to see; "is typing" kept
        // lighting up for every client of the room.
        var afterMute = adminHub.Expect<TypingDto>(RealtimeNames.ClientEvents.Typing, typing => typing.UserId == member.User.Id);
        await Task.Delay(2500); // the typing budget refills at one every two seconds
        await memberHub.SendAsync(RealtimeNames.HubMethods.StartTyping, room.Id);
        await Assert.ThrowsAsync<TimeoutException>(() => afterMute.Task.WaitAsync(StaysAway));
    }

    [Fact]
    public async Task A_membership_call_that_changes_nothing_tells_nobody()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "member");
        using var owner = factory.CreateClientWithToken(admin.AccessToken);
        var (room, _) = await TestRooms.CreateAsync(owner, admin, "Squad");

        await using var memberHub = new HubParticipant(factory, member.AccessToken);
        await memberHub.StartAsync();

        // Removing someone who never was a member: every such call used to
        // make all devices of that member reload their room list, with the
        // member's own request budget.
        var removedNonMember = memberHub.Expect<Guid>(RealtimeNames.ClientEvents.ChannelAccessChanged);
        using (var remove = await owner.DeleteAsync($"/api/channels/{room.Id}/members/{member.User.Id}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, remove.StatusCode);
        }

        await Assert.ThrowsAsync<TimeoutException>(() => removedNonMember.Task.WaitAsync(StaysAway));

        // A real change is announced.
        var added = memberHub.Expect<Guid>(RealtimeNames.ClientEvents.ChannelAccessChanged);
        using (var add = await owner.PostAsync($"/api/channels/{room.Id}/members/{member.User.Id}", null))
        {
            Assert.Equal(HttpStatusCode.NoContent, add.StatusCode);
        }

        Assert.Equal(room.Id, await added.Task.WaitAsync(Arrives));

        // Adding a member again is not.
        var addedAgain = memberHub.Expect<Guid>(RealtimeNames.ClientEvents.ChannelAccessChanged);
        using (var again = await owner.PostAsync($"/api/channels/{room.Id}/members/{member.User.Id}", null))
        {
            Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
        }

        await Assert.ThrowsAsync<TimeoutException>(() => addedAgain.Task.WaitAsync(StaysAway));
    }

    [Fact]
    public async Task Creating_or_joining_a_private_room_reaches_the_accounts_other_devices()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "member");
        using var owner = factory.CreateClientWithToken(admin.AccessToken);
        using var joiner = factory.CreateClientWithToken(member.AccessToken);

        // The "other device": a realtime connection of the same account.
        await using var ownerDevice = new HubParticipant(factory, admin.AccessToken);
        await using var joinerDevice = new HubParticipant(factory, member.AccessToken);
        await ownerDevice.StartAsync();
        await joinerDevice.StartAsync();

        var created = ownerDevice.Expect<Guid>(RealtimeNames.ClientEvents.ChannelAccessChanged);
        var (room, code) = await TestRooms.CreateAsync(owner, admin, "Squad");
        Assert.Equal(room.Id, await created.Task.WaitAsync(Arrives));

        var joined = joinerDevice.Expect<Guid>(RealtimeNames.ClientEvents.ChannelAccessChanged);
        using var join = await joiner.PostAsJsonAsync("/api/channels/private/join", TestRooms.Join(member.User.Id, code));
        Assert.Equal(HttpStatusCode.OK, join.StatusCode);
        Assert.Equal(room.Id, await joined.Task.WaitAsync(Arrives));
    }

    [Fact]
    public async Task Sending_over_http_draws_from_the_same_budget_as_the_realtime_connection()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];

        var statuses = new List<HttpStatusCode>();
        for (var index = 0; index < 12; index++)
        {
            using var response = await client.PostAsJsonAsync(
                $"/api/channels/{room.Id}/messages",
                new QuickReplyRequest($"message {index}"));
            statuses.Add(response.StatusCode);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                Assert.Equal("rate_limited", await TestHttp.ReadErrorCodeAsync(response));
            }
        }

        // Eight at once, then about one a second: the HTTP endpoints used to
        // allow 120 at once per address, on top of the realtime budget.
        Assert.InRange(statuses.Count(status => status == HttpStatusCode.OK), 8, 10);
        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);

        await using var hub = new HubParticipant(factory, admin.AccessToken);
        await hub.StartAsync();
        var refused = await Assert.ThrowsAsync<HubException>(async () =>
        {
            for (var index = 0; index < 4; index++)
            {
                await hub.SendAsync(RealtimeNames.HubMethods.SendMessage, room.Id, "over the hub", null, null, null, null);
            }
        });
        Assert.Equal("rate_limited", HubError.ExtractCode(refused.Message));
    }

    [Fact]
    public async Task The_server_sends_through_the_manager_that_does_not_wait_for_slow_clients()
    {
        await using var factory = new InfernoServerFactory();
        await factory.RegisterFirstAdminAsync();

        // Registered after AddSignalR so that it replaces the default; a
        // change in that order would silently bring the waiting back.
        var manager = factory.Services.GetService(
            typeof(HubLifetimeManager<Inferno.Server.Hubs.ChatHub>));

        Assert.IsType<Inferno.Server.Hubs.NonBlockingHubLifetimeManager<Inferno.Server.Hubs.ChatHub>>(manager);
    }

    [Fact]
    public async Task A_frame_upload_without_a_running_share_is_refused_before_it_is_read()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];

        using var content = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xD9]);
        using var response = await client.PostAsync($"/api/screenshare/{room.Id}/frame", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("screen_share_not_found", await TestHttp.ReadErrorCodeAsync(response));
    }
}

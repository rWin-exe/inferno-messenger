using System.Net.Http.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Server.Data;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;
using Xunit;

namespace Inferno.IntegrationTests;

public sealed class ModerationFlowTests
{
    [Theory]
    [InlineData("ban")]
    [InlineData("kick")]
    public async Task Ban_and_kick_close_the_targets_live_connection(string action)
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "rowdy");

        // WebSockets only: a long-polling client re-authenticates on every poll
        // and would be cut off by the JWT ban check anyway. A real desktop
        // client holds one WebSocket for hours.
        await using var hub = new HubParticipant(factory, member.AccessToken, HttpTransportType.WebSockets);
        var forcedLogout = hub.Expect<string>(RealtimeNames.ClientEvents.ForceLogout);
        var closed = hub.ExpectClosed();
        await hub.StartAsync();

        using var adminClient = factory.CreateClientWithToken(admin.AccessToken);
        var path = action == "ban"
            ? $"/api/admin/users/{member.User.Id}/ban"
            : $"/api/moderation/users/{member.User.Id}/kick";
        using var response = await adminClient.PostAsJsonAsync(path, new ModerationActionRequest("test"));
        response.EnsureSuccessStatusCode();

        // A well-behaved client is told why first ...
        var reason = await forcedLogout.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.StartsWith(action == "ban" ? "banned" : "kicked", reason);

        // ... and the server closes the socket even if the client ignores it.
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Theory]
    [InlineData("mute")]
    [InlineData("kick")]
    [InlineData("ban")]
    public async Task Moderation_ends_the_targets_running_screen_share(string action)
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "streamer");
        using var adminClient = factory.CreateClientWithToken(admin.AccessToken);
        using var memberClient = factory.CreateClientWithToken(member.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(adminClient))[0];
        await using var call = await ScreenShareTesting.JoinVoiceAsync(factory, member.AccessToken, room.Id);

        (await memberClient.PostAsync($"/api/screenshare/{room.Id}/start", null)).EnsureSuccessStatusCode();
        (await UploadFrameAsync(memberClient, room.Id, member.User.Id)).EnsureSuccessStatusCode();

        // A viewer in the room is told that the share ended.
        await using var viewer = new HubParticipant(factory, admin.AccessToken, HttpTransportType.WebSockets);
        var stopped = viewer.Expect<ScreenShareInfoDto>(
            RealtimeNames.ClientEvents.ScreenShareStopped,
            info => info.ChannelId == room.Id);
        await viewer.StartAsync();

        var path = action switch
        {
            "mute" => $"/api/moderation/users/{member.User.Id}/mute",
            "kick" => $"/api/moderation/users/{member.User.Id}/kick",
            _ => $"/api/admin/users/{member.User.Id}/ban"
        };
        using var response = await adminClient.PostAsJsonAsync(path, new ModerationActionRequest("test", 10));
        response.EnsureSuccessStatusCode();

        var info = await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(member.User.Id, info.OwnerId);

        // The room is free again, and the moderated user cannot keep feeding it.
        using var current = await adminClient.GetAsync($"/api/screenshare/{room.Id}");
        Assert.Equal(System.Net.HttpStatusCode.NoContent, current.StatusCode);
        using var frame = await UploadFrameAsync(memberClient, room.Id, member.User.Id);
        Assert.False(frame.IsSuccessStatusCode);
    }

    private static async Task<HttpResponseMessage> UploadFrameAsync(HttpClient client, Guid channelId, Guid ownerId)
    {
        using var content = new ByteArrayContent(ScreenShareTesting.SealedFrame(channelId, ownerId, 1));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        return await client.PostAsync($"/api/screenshare/{channelId}/frame", content);
    }

    [Fact]
    public async Task Two_admins_demoting_each_other_leave_one_admin()
    {
        for (var round = 0; round < 5; round++)
        {
            await using var factory = new InfernoServerFactory();
            var first = await factory.RegisterFirstAdminAsync();
            var second = await factory.RegisterInvitedUserAsync(first.AccessToken, "second");
            using var firstClient = factory.CreateClientWithToken(first.AccessToken);
            (await firstClient.PatchAsJsonAsync(
                $"/api/admin/users/{second.User.Id}/role",
                new SetRoleRequest(InfernoRoles.Admin))).EnsureSuccessStatusCode();
            using var secondClient = factory.CreateClientWithToken(second.AccessToken);

            await Task.WhenAll(
                firstClient.PatchAsJsonAsync(
                    $"/api/admin/users/{second.User.Id}/role",
                    new SetRoleRequest(InfernoRoles.Member)),
                secondClient.PatchAsJsonAsync(
                    $"/api/admin/users/{first.User.Id}/role",
                    new SetRoleRequest(InfernoRoles.Member)));

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<InfernoDbContext>();
            Assert.Equal(1, await db.Users.CountAsync(user => user.Role == InfernoRoles.Admin));
        }
    }
}


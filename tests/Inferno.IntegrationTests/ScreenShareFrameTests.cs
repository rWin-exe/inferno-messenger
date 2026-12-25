using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Inferno.Server.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;
using Xunit;

namespace Inferno.IntegrationTests;

public sealed class ScreenShareFrameTests
{
    [Fact]
    public async Task Unchanged_frames_are_answered_with_304()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];
        await using var call = await ScreenShareTesting.JoinVoiceAsync(factory, admin.AccessToken, room.Id);

        (await client.PostAsync($"/api/screenshare/{room.Id}/start", null)).EnsureSuccessStatusCode();
        await UploadFrameAsync(client, room.Id, admin.User.Id, 1);

        using var first = await client.GetAsync($"/api/screenshare/{room.Id}/frame");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var etag = first.Headers.ETag;
        Assert.NotNull(etag);

        using var unchanged = new HttpRequestMessage(HttpMethod.Get, $"/api/screenshare/{room.Id}/frame");
        unchanged.Headers.IfNoneMatch.Add(etag);
        using var notModified = await client.SendAsync(unchanged);
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
        Assert.Empty(await notModified.Content.ReadAsByteArrayAsync());

        await UploadFrameAsync(client, room.Id, admin.User.Id, 2);
        using var changed = new HttpRequestMessage(HttpMethod.Get, $"/api/screenshare/{room.Id}/frame");
        changed.Headers.IfNoneMatch.Add(etag);
        using var fresh = await client.SendAsync(changed);
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        Assert.NotEqual(etag, fresh.Headers.ETag);
    }

    [Fact]
    public async Task A_share_whose_owner_stops_sending_is_announced_as_stopped()
    {
        // Only the share's clock runs ahead: tokens and everything else keep
        // the real time.
        var shareClock = new OffsetClock();
        await using var factory = new InfernoServerFactory(configureServices: services =>
            services.AddSingleton(provider => new ScreenShareService(
                provider.GetRequiredService<ChannelService>(),
                provider.GetRequiredService<VoiceSessionManager>(),
                shareClock,
                provider.GetRequiredService<ILogger<ScreenShareService>>())));
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "crashy");
        using var memberClient = factory.CreateClientWithToken(member.AccessToken);
        using var adminClient = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(adminClient))[0];
        await using var call = await ScreenShareTesting.JoinVoiceAsync(factory, member.AccessToken, room.Id);

        (await memberClient.PostAsync($"/api/screenshare/{room.Id}/start", null)).EnsureSuccessStatusCode();
        await UploadFrameAsync(memberClient, room.Id, member.User.Id, 1);

        await using var viewer = new HubParticipant(factory, admin.AccessToken, HttpTransportType.WebSockets);
        var stopped = viewer.Expect<ScreenShareInfoDto>(
            RealtimeNames.ClientEvents.ScreenShareStopped,
            info => info.ChannelId == room.Id);
        await viewer.StartAsync();

        // The sharer's app crashed: no frame for longer than the server waits.
        shareClock.Offset = TimeSpan.FromSeconds(13);

        // Nobody touches the room's share; the sweep alone tells the room.
        var info = await stopped.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(member.User.Id, info.OwnerId);
        using var current = await adminClient.GetAsync($"/api/screenshare/{room.Id}");
        Assert.Equal(HttpStatusCode.NoContent, current.StatusCode);
    }

    private sealed class OffsetClock : TimeProvider
    {
        private long _offsetTicks;

        public TimeSpan Offset
        {
            get => TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));
            set => Interlocked.Exchange(ref _offsetTicks, value.Ticks);
        }

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + Offset;
    }

    [Fact]
    public async Task Only_members_of_the_call_share_and_watch_and_only_sealed_images()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "watcher");
        using var adminClient = factory.CreateClientWithToken(admin.AccessToken);
        using var memberClient = factory.CreateClientWithToken(member.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(adminClient))[0];

        // Outside the call nobody shares.
        using (var refused = await adminClient.PostAsync($"/api/screenshare/{room.Id}/start", null))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("screen_share_needs_voice", await TestHttp.ReadErrorCodeAsync(refused));
        }

        await using var call = await ScreenShareTesting.JoinVoiceAsync(factory, admin.AccessToken, room.Id);
        (await adminClient.PostAsync($"/api/screenshare/{room.Id}/start", null)).EnsureSuccessStatusCode();

        // A plain image is not taken: the server only holds sealed ones.
        using (var jpeg = new ByteArrayContent([0xFF, 0xD8, 0x01, 0xFF, 0xD9]))
        {
            jpeg.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            using var plain = await adminClient.PostAsync($"/api/screenshare/{room.Id}/frame", jpeg);
            Assert.Equal(HttpStatusCode.BadRequest, plain.StatusCode);
            Assert.Equal("screen_frame_invalid", await TestHttp.ReadErrorCodeAsync(plain));
        }

        var sealedFrame = ScreenShareTesting.SealedFrame(room.Id, admin.User.Id, 7);
        await UploadFrameAsync(adminClient, room.Id, sealedFrame);

        // A member of the room outside the call sees that there is a share,
        // but gets not even the ciphertext.
        using (var info = await memberClient.GetAsync($"/api/screenshare/{room.Id}"))
        {
            Assert.Equal(HttpStatusCode.OK, info.StatusCode);
        }

        using (var outside = await memberClient.GetAsync($"/api/screenshare/{room.Id}/frame"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, outside.StatusCode);
            Assert.Equal("screen_share_needs_voice", await TestHttp.ReadErrorCodeAsync(outside));
        }

        // In the call, the image arrives exactly as it was sealed.
        await using var watcher = await ScreenShareTesting.JoinVoiceAsync(factory, member.AccessToken, room.Id);
        using var inside = await memberClient.GetAsync($"/api/screenshare/{room.Id}/frame");
        Assert.Equal(HttpStatusCode.OK, inside.StatusCode);
        Assert.Equal(sealedFrame, await inside.Content.ReadAsByteArrayAsync());
        Assert.Equal("application/octet-stream", inside.Content.Headers.ContentType?.MediaType);
    }

    private static Task UploadFrameAsync(HttpClient client, Guid channelId, Guid ownerId, byte marker) =>
        UploadFrameAsync(client, channelId, ScreenShareTesting.SealedFrame(channelId, ownerId, marker));

    private static async Task UploadFrameAsync(HttpClient client, Guid channelId, byte[] frame)
    {
        using var content = new ByteArrayContent(frame);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        (await client.PostAsync($"/api/screenshare/{channelId}/frame", content)).EnsureSuccessStatusCode();
    }
}

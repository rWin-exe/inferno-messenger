using System.Net;
using System.Net.Http.Json;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.IntegrationTests;

public sealed class ServerEndpointTests
{
    [Fact]
    public async Task Health_and_ready_respond_without_authentication()
    {
        await using var factory = new InfernoServerFactory();
        using var client = factory.CreateClient();

        using var health = await client.GetAsync("/healthz");
        using var ready = await client.GetAsync("/readyz");

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal("ok", Assert.IsType<StatusPayload>(await health.Content.ReadFromJsonAsync<StatusPayload>()).Status);
        Assert.Equal("ready", Assert.IsType<StatusPayload>(await ready.Content.ReadFromJsonAsync<StatusPayload>()).Status);
    }

    [Fact]
    public async Task Server_info_publishes_version_protocol_and_effective_limits()
    {
        await using var factory = new InfernoServerFactory();
        using var client = factory.CreateClient();

        var info = await client.GetFromJsonAsync<ServerInfoDto>("/api/server/info");

        Assert.NotNull(info);
        Assert.Equal(InfernoInfo.Version, info.Version);
        Assert.Equal(InfernoInfo.ProtocolVersion, info.ProtocolVersion);
        Assert.True(info.SetupRequired, "A fresh server must report that setup is required.");

        Assert.NotNull(info.Limits);
        Assert.Equal(InfernoLimits.Default.MessageMaxLength, info.Limits.MessageMaxLength);
        Assert.Equal(InfernoLimits.Default.MaxAttachmentsPerMessage, info.Limits.MaxAttachmentsPerMessage);
        Assert.Equal(InfernoLimits.Default.MaxAttachmentBytes, info.Limits.MaxAttachmentBytes);
    }

    [Fact]
    public async Task Server_info_publishes_the_port_the_voice_relay_actually_bound()
    {
        await using var factory = new InfernoServerFactory();
        using var client = factory.CreateClient();

        // Port 0 is configured, so the published value only becomes meaningful
        // once the hosted relay service has bound its socket.
        var boundPort = await factory.WaitForVoiceRelayAsync();
        var info = await client.GetFromJsonAsync<ServerInfoDto>("/api/server/info");

        Assert.NotNull(info);
        Assert.Equal(boundPort, info.VoicePort);
        Assert.NotEqual(0, info.VoicePort);
    }

    [Fact]
    public async Task Screen_share_frames_are_rejected_beyond_the_size_limit_even_when_chunked()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var room = (await TestHttp.GetChannelsAsync(client))[0];
        await using var call = await ScreenShareTesting.JoinVoiceAsync(factory, admin.AccessToken, room.Id);

        // Only the sharing member's frames are read at all.
        using (var start = await client.PostAsync($"/api/screenshare/{room.Id}/start", null))
        {
            start.EnsureSuccessStatusCode();
        }

        using var content = new StreamContent(new MemoryStream(new byte[3 * 1024 * 1024]));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/screenshare/{room.Id}/frame")
        {
            Content = content
        };
        request.Headers.TransferEncodingChunked = true;

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("screen_frame_invalid", await TestHttp.ReadErrorCodeAsync(response));
    }

    [Fact]
    public async Task Protected_endpoints_reject_a_missing_token()
    {
        await using var factory = new InfernoServerFactory();
        using var client = factory.CreateClient();

        using var channels = await client.GetAsync("/api/channels");
        using var adminUsers = await client.GetAsync("/api/admin/users");

        Assert.Equal(HttpStatusCode.Unauthorized, channels.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, adminUsers.StatusCode);
    }

    [Fact]
    public async Task Responses_carry_hardening_headers_and_no_server_header()
    {
        await using var factory = new InfernoServerFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/healthz");

        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
        Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cache-Control")));
        Assert.False(response.Headers.Contains("Server"), "Kestrel must not advertise itself.");
    }

    private sealed record StatusPayload(string Status);
}

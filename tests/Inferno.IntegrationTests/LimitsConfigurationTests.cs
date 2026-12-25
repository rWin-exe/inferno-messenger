using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Server.Data;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Proves that the limits published in <c>/api/server/info</c> are the same
/// limits the server enforces, and that a malformed configuration is clamped
/// instead of producing an unsafe server.
/// </summary>
public sealed class LimitsConfigurationTests
{
    [Fact]
    public async Task A_configured_message_length_limit_is_published_and_enforced_over_the_wire()
    {
        await using var factory = new InfernoServerFactory(new Dictionary<string, string?>
        {
            ["Inferno:Limits:MessageMaxLength"] = "12"
        });
        var admin = await factory.RegisterFirstAdminAsync();

        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var info = await client.GetFromJsonAsync<ServerInfoDto>("/api/server/info");
        Assert.NotNull(info?.Limits);
        Assert.Equal(12, info.Limits!.MessageMaxLength);

        var room = (await TestHttp.GetChannelsAsync(client))[0];
        await using var hub = new HubParticipant(factory, admin.AccessToken);
        await hub.StartAsync();

        await hub.SendAsync(
            RealtimeNames.HubMethods.SendMessage,
            room.Id,
            "123456789012",
            Guid.NewGuid().ToString("N"),
            null,
            null,
            null);

        var rejected = await Assert.ThrowsAsync<HubException>(() => hub.SendAsync(
            RealtimeNames.HubMethods.SendMessage,
            room.Id,
            "1234567890123",
            Guid.NewGuid().ToString("N"),
            null,
            null,
            null));
        Assert.Equal("message_invalid", HubError.ExtractCode(rejected.Message));

        var page = await client.GetFromJsonAsync<MessagePageDto>($"/api/channels/{room.Id}/messages");
        Assert.NotNull(page);
        Assert.Equal("123456789012", Assert.Single(page.Messages).Content);
    }

    [Fact]
    public async Task A_configured_username_policy_is_enforced_at_registration()
    {
        await using var factory = new InfernoServerFactory(new Dictionary<string, string?>
        {
            ["Inferno:Limits:UsernameMinLength"] = "9"
        });

        using var client = factory.CreateClient();
        var setupCode = factory.Services.GetRequiredService<Inferno.Server.Auth.SetupCode>().EnsureLogged();
        using var tooShort = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest("founder", "Founder", "a-very-long-test-password", setupCode));

        Assert.Equal(HttpStatusCode.BadRequest, tooShort.StatusCode);
        Assert.Equal("invalid_username", await TestHttp.ReadErrorCodeAsync(tooShort));

        using var longEnough = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest("founderchief", "Founder", "a-very-long-test-password", setupCode));

        longEnough.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Out_of_range_limit_values_are_clamped_to_safe_bounds()
    {
        await using var factory = new InfernoServerFactory(new Dictionary<string, string?>
        {
            ["Inferno:Limits:MessageMaxLength"] = "99999999",
            ["Inferno:Limits:PasswordMinLength"] = "1",
            ["Inferno:Limits:UsernameMinLength"] = "50",
            ["Inferno:Limits:UsernameMaxLength"] = "10",
            ["Inferno:Limits:MaxAttachmentBytes"] = "1",
            ["Inferno:Limits:MaxConnectionsPerUser"] = "0",
            ["Inferno:Resources:MaxConcurrentConnections"] = "1"
        });

        using var client = factory.CreateClient();
        var info = await client.GetFromJsonAsync<ServerInfoDto>("/api/server/info");
        Assert.NotNull(info?.Limits);

        var limits = info.Limits!;
        Assert.Equal(20_000, limits.MessageMaxLength);
        Assert.Equal(8, limits.PasswordMinLength);
        // A minimum above the maximum must be repaired, not left inverted.
        Assert.True(limits.UsernameMinLength <= limits.UsernameMaxLength);
        Assert.Equal(1024 * 1024, limits.MaxAttachmentBytes);
        Assert.Equal(1, limits.MaxConnectionsPerUser);

        // Clamped but still functional: the server answers requests normally.
        using var health = await client.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [Fact]
    public async Task An_unknown_log_level_falls_back_to_information_without_blocking_startup()
    {
        await using var factory = new InfernoServerFactory(new Dictionary<string, string?>
        {
            ["Inferno:Logging:Level"] = "not-a-level"
        });

        using var client = factory.CreateClient();
        using var health = await client.GetAsync("/healthz");

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [Fact]
    public async Task Configured_invite_length_produces_a_clean_hint()
    {
        await using var factory = new InfernoServerFactory(new Dictionary<string, string?>
        {
            ["Inferno:Limits:InviteCodeLength"] = "9"
        });
        var admin = await factory.RegisterFirstAdminAsync();

        using var client = factory.CreateClientWithToken(admin.AccessToken);
        using var response = await client.PostAsJsonAsync(
            "/api/admin/invites",
            new CreateInviteRequest(ExpiresInDays: 1, MaxUses: 1));
        response.EnsureSuccessStatusCode();
        var invite = await InfernoServerFactory.ReadJsonAsync<InviteDto>(response);
        var code = invite.Code ?? throw new InvalidOperationException("The invite response did not contain a code.");
        Assert.Equal(9, code.Replace("-", string.Empty, StringComparison.Ordinal).Length);

        await using var db = await factory.Services
            .GetRequiredService<IDbContextFactory<InfernoDbContext>>()
            .CreateDbContextAsync();
        var stored = await db.Invites.AsNoTracking().SingleAsync(item => item.Id == invite.Id);
        Assert.Equal(4, stored.CodeHint.Length);
        Assert.DoesNotContain("-", stored.CodeHint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_attachment_size_limit_reaches_the_upload_endpoint()
    {
        await using var factory = new InfernoServerFactory(new Dictionary<string, string?>
        {
            // Smallest allowed value: 1 MiB.
            ["Inferno:Limits:MaxAttachmentBytes"] = "1048576"
        });
        var admin = await factory.RegisterFirstAdminAsync();

        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var info = await client.GetFromJsonAsync<ServerInfoDto>("/api/server/info");
        Assert.Equal(1024 * 1024, info?.Limits?.MaxAttachmentBytes);

        // 1.5 MiB: over the configured 1 MiB cap but under the derived request
        // body limit, so the rejection comes from the attachment service rather
        // than from a transport-level 413.
        using var content = new MultipartFormDataContent
        {
            { new ByteArrayContent(new byte[3 * 512 * 1024]), "file", "too-big.bin" }
        };
        using var response = await client.PostAsync("/api/attachments", content);

        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal("attachment_too_large", await TestHttp.ReadErrorCodeAsync(response));
    }

    [Fact]
    public async Task An_upload_over_the_unsent_budget_is_refused_before_its_body_is_read()
    {
        await using var factory = new InfernoServerFactory(new Dictionary<string, string?>
        {
            // 1 MiB per file: four unsent ones fill the budget.
            ["Inferno:Limits:MaxAttachmentBytes"] = "1048576"
        });
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);

        for (var index = 0; index < 4; index++)
        {
            using var content = new MultipartFormDataContent
            {
                { new ByteArrayContent(new byte[1024 * 1024]), "file", $"voll-{index}.bin" }
            };
            using var stored = await client.PostAsync("/api/attachments", content);
            stored.EnsureSuccessStatusCode();
        }

        // The body stalls after its start until the answer is in: a server
        // that read the body first would only answer once it is released.
        // (The default test client buffers request bodies to follow
        // redirects; the app's client follows none.)
        using var direct = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        direct.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", admin.AccessToken);
        using var stalled = new StallingContent(declaredLength: 512 * 1024, sentBeforeStall: 16 * 1024);
        var sending = direct.PostAsync("/api/attachments", stalled);
        var answeredFirst = await Task.WhenAny(sending, Task.Delay(TimeSpan.FromSeconds(20))) == sending;
        stalled.Release();
        using var refused = await sending;

        Assert.True(answeredFirst, "The server waited for the body before refusing the upload.");
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal("attachment_quota", await TestHttp.ReadErrorCodeAsync(refused));
    }

    [Fact]
    public async Task An_attachment_downloads_with_its_name_type_and_content()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var content = Enumerable.Range(0, 200_000).Select(index => (byte)(index * 7)).ToArray();
        using var form = new MultipartFormDataContent
        {
            {
                new ByteArrayContent(content)
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png") }
                },
                "file",
                "Grüße & Bild.png"
            }
        };
        using var uploaded = await client.PostAsync("/api/attachments", form);
        uploaded.EnsureSuccessStatusCode();
        var attachment = await InfernoServerFactory.ReadJsonAsync<AttachmentDto>(uploaded);

        // The uploader may fetch an upload that no message uses yet.
        using var download = await client.GetAsync($"/api/attachments/{attachment.Id}");

        download.EnsureSuccessStatusCode();
        Assert.Equal("image/png", download.Content.Headers.ContentType?.MediaType);
        Assert.Equal(content.Length, download.Content.Headers.ContentLength);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("Grüße & Bild.png", download.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.Equal(content, await download.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task An_upload_without_a_file_field_is_a_bad_request()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);

        using var wrongField = new MultipartFormDataContent
        {
            { new ByteArrayContent([1, 2, 3]), "datei", "a.bin" }
        };
        using var response = await client.PostAsync("/api/attachments", wrongField);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("attachment_missing", await TestHttp.ReadErrorCodeAsync(response));

        using var json = await client.PostAsJsonAsync("/api/attachments", new { file = "abc" });
        Assert.Equal(HttpStatusCode.BadRequest, json.StatusCode);
        Assert.Equal("attachment_missing", await TestHttp.ReadErrorCodeAsync(json));
    }

    /// <summary>
    /// Multipart content that announces its length, sends the start and then
    /// waits for <see cref="Release"/> before sending the rest.
    /// </summary>
    private sealed class StallingContent : HttpContent
    {
        private readonly long _declaredLength;
        private readonly int _sentBeforeStall;
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _released.TrySetResult();

        public StallingContent(long declaredLength, int sentBeforeStall)
        {
            _declaredLength = declaredLength;
            _sentBeforeStall = sentBeforeStall;
            Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("multipart/form-data; boundary=stall");
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            await SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var head = "--stall\r\nContent-Disposition: form-data; name=\"file\"; filename=\"big.bin\"\r\nContent-Type: application/octet-stream\r\n\r\n"u8.ToArray();
            var tail = "\r\n--stall--\r\n"u8.ToArray();
            await stream.WriteAsync(head, cancellationToken);
            await stream.WriteAsync(new byte[_sentBeforeStall], cancellationToken);
            await stream.FlushAsync(cancellationToken);
            await _released.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            try
            {
                var rest = _declaredLength - head.Length - _sentBeforeStall - tail.Length;
                await stream.WriteAsync(new byte[rest], cancellationToken);
                await stream.WriteAsync(tail, cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
            {
                // The server answered without reading the body.
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _declaredLength;
            return true;
        }
    }

    [Fact]
    public async Task The_default_limits_match_the_published_contract_defaults()
    {
        await using var factory = new InfernoServerFactory();
        using var client = factory.CreateClient();

        var info = await client.GetFromJsonAsync<ServerInfoDto>("/api/server/info");

        Assert.NotNull(info?.Limits);
        Assert.Equal(InfernoLimits.Default.MessageMaxLength, info.Limits.MessageMaxLength);
        Assert.Equal(InfernoLimits.Default.PasswordMinLength, info.Limits.PasswordMinLength);
        Assert.Equal(InfernoLimits.Default.InviteCodeLength, info.Limits.InviteCodeLength);
        Assert.Equal(InfernoLimits.Default.MaxConnectionsPerUser, info.Limits.MaxConnectionsPerUser);
    }
}

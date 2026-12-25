using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Inferno.Client.Services;
using Inferno.Client.ViewModels;
using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Security notices are kept until one of the account's devices handles
/// them: a device that was offline sees what happened, a handled notice
/// goes away on every device, and the store stays bounded.
/// </summary>
public sealed class SecurityNoticeStoreTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private readonly InfernoServerFactory _factory = new(new Dictionary<string, string?>
    {
        // Several devices sign in from one address.
        ["Inferno:RateLimits:AuthPermit"] = "1000"
    });

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task A_device_that_was_offline_finds_the_notice_when_it_connects_and_the_actor_does_not_show_it()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");

        // The phone is offline while a script signs in with the password.
        var script = await LoginAsync("anna");

        await using var realtime = CreateRealtime(phone);
        await realtime.ConnectAsync();
        var notices = await phone.Api.GetSecurityNoticesAsync();

        var signIn = Assert.Single(notices, notice => notice.Kind == SecurityNoticeKinds.SignedIn && notice.SubjectId == script.SessionId);
        Assert.True(signIn.Id > 0);
        Assert.Equal("curl 8.5.0", signIn.Detail);
        Assert.Equal(script.SessionId, signIn.ActorSessionId);
        Assert.Equal(notices.Select(notice => notice.Id).OrderByDescending(id => id), notices.Select(notice => notice.Id));

        // The phone shows it; the sign-in that caused it would not.
        Assert.False(ShellViewModel.IsOwnSecurityNotice(signIn, phone.Session.SessionId, phone.E2ee.DeviceId));
        Assert.True(ShellViewModel.IsOwnSecurityNotice(signIn, script.SessionId, null));

        // The phone's own encryption key is kept for the account's other
        // devices and not shown on the phone. Its sign-in came before the
        // device existed and is not even listed for it.
        Assert.DoesNotContain(notices, notice => notice.Kind == SecurityNoticeKinds.SignedIn && notice.SubjectId == phone.Session.SessionId);
        var ownKey = Assert.Single(notices, notice => notice.Kind == SecurityNoticeKinds.DeviceKeyAdded && notice.SubjectId == phone.E2ee.DeviceId);
        Assert.True(ShellViewModel.IsOwnSecurityNotice(ownKey, phone.Session.SessionId, phone.E2ee.DeviceId));
    }

    [Fact]
    public async Task A_handled_notice_is_gone_for_the_whole_account()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        using var tablet = await ClientDevice.SignInAsync(_factory, "anna");
        await using var tabletRealtime = CreateRealtime(tablet);
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handled = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        tabletRealtime.PresenceSnapshotReceived += _ => registered.TrySetResult();
        tabletRealtime.SecurityNoticeHandled += id => handled.TrySetResult(id);
        await tabletRealtime.ConnectAsync();
        await registered.Task.WaitAsync(Patience);

        var notice = Assert.Single(
            await phone.Api.GetSecurityNoticesAsync(),
            item => item.Kind == SecurityNoticeKinds.SignedIn && item.SubjectId == tablet.Session.SessionId);

        // Another account cannot handle it: a sign-in without a confirmed
        // device handles nothing at all.
        var bert = await LoginAsync("bert");
        using (var bertClient = _factory.CreateClientWithToken(bert.AccessToken))
        {
            using var refused = await bertClient.DeleteAsync($"/api/account/notices/{notice.Id}");
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("device_not_confirmed", await TestHttp.ReadErrorCodeAsync(refused));
        }

        Assert.Contains(await phone.Api.GetSecurityNoticesAsync(), item => item.Id == notice.Id);

        // "Das war ich" on the phone: the tablet is told and drops it.
        await phone.Api.HandleSecurityNoticeAsync(notice.Id);
        Assert.Equal(notice.Id, await handled.Task.WaitAsync(Patience));
        Assert.DoesNotContain(await tablet.Api.GetSecurityNoticesAsync(), item => item.Id == notice.Id);
        Assert.DoesNotContain(await phone.Api.GetSecurityNoticesAsync(), item => item.Id == notice.Id);

        // Handling it a second time is no error.
        await phone.Api.HandleSecurityNoticeAsync(notice.Id);
    }

    [Fact]
    public async Task Signals_between_devices_are_pushed_but_not_kept()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        using var tablet = await ClientDevice.SignInAsync(_factory, "anna");
        await using var hub = new HubParticipant(_factory, tablet.Session.AccessToken!, HttpTransportType.WebSockets);
        var signal = hub.Expect<SecurityNoticeDto>(
            RealtimeNames.ClientEvents.SecurityNotice,
            item => item.Kind == SecurityNoticeKinds.DevicePairingMessage);
        await hub.StartAsync();

        await phone.Api.SendDevicePairingMessageAsync(new DevicePairingMessageRequest(
            phone.E2ee.DeviceId!.Value,
            tablet.E2ee.DeviceId!.Value,
            "step"));

        var received = await signal.Task.WaitAsync(Patience);
        Assert.Equal(0, received.Id);
        Assert.Null(received.ActorSessionId);
        Assert.DoesNotContain(
            await tablet.Api.GetSecurityNoticesAsync(),
            item => item.Kind is SecurityNoticeKinds.DevicePairingMessage or SecurityNoticeKinds.IdentityTransferAvailable);
    }

    [Fact]
    public async Task The_store_keeps_fifty_notices_and_the_cleanup_drops_old_ones_and_ended_sessions()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        var ended = await LoginAsync("anna");
        using (var anonymous = _factory.CreateClient())
        {
            (await anonymous.PostAsJsonAsync("/api/auth/logout", new LogoutRequest(ended.RefreshToken))).EnsureSuccessStatusCode();
        }

        var expiring = await LoginAsync("anna");

        // More than an account keeps: the oldest go.
        var notifier = _factory.Services.GetRequiredService<SecurityNotifier>();
        for (var index = 0; index < SecurityNotifier.MaxPerAccount + 5; index++)
        {
            await notifier.NotifyAsync(admin.User.Id, SecurityNoticeKinds.PasskeyRemoved, $"Passkey {index}");
        }

        using var client = _factory.CreateClientWithToken(admin.AccessToken);
        var kept = await client.GetFromJsonAsync<SecurityNoticeDto[]>("/api/account/notices");
        Assert.Equal(SecurityNotifier.MaxPerAccount, kept!.Length);
        Assert.Equal($"Passkey {SecurityNotifier.MaxPerAccount + 4}", kept[0].Detail);
        Assert.Equal("Passkey 5", kept[^1].Detail);

        // A month on: the oldest notice and the ended session are due, and
        // the other sign-in's refresh token has run out.
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<InfernoDbContext>>();
        var monthAgo = DateTimeOffset.UtcNow.AddDays(-31);
        var oldest = kept[^1].Id;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            await db.SecurityNotices
                .Where(notice => notice.Id == oldest)
                .ExecuteUpdateAsync(setters => setters.SetProperty(notice => notice.CreatedAt, monthAgo));
            await db.UserSessions
                .Where(session => session.Id == ended.SessionId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.RevokedAt, monthAgo));
            await db.RefreshTokens
                .Where(token => token.SessionId == expiring.SessionId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(token => token.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        }

        // Not listed even before the cleanup: it can never come back.
        Assert.DoesNotContain(
            await client.GetFromJsonAsync<AccountDeviceDto[]>("/api/account/devices") ?? [],
            row => row.SessionId == expiring.SessionId);

        var retention = _factory.Services.GetServices<IHostedService>().OfType<RetentionService>().Single();
        await retention.SweepAsync(CancellationToken.None);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            Assert.False(await db.SecurityNotices.AnyAsync(notice => notice.Id == oldest));
            Assert.Equal(SecurityNotifier.MaxPerAccount - 1, await db.SecurityNotices.CountAsync(notice => notice.UserId == admin.User.Id));
            Assert.False(await db.UserSessions.AnyAsync(session => session.Id == ended.SessionId));
            Assert.False(await db.RefreshTokens.AnyAsync(token => token.SessionId == ended.SessionId));
            var expired = await db.UserSessions.SingleAsync(session => session.Id == expiring.SessionId);
            Assert.NotNull(expired.RevokedAt);
            Assert.Equal("expired", expired.RevokedReason);
            Assert.Null((await db.UserSessions.SingleAsync(session => session.Id == admin.SessionId)).RevokedAt);
        }
    }

    private RealtimeClient CreateRealtime(ClientDevice device)
    {
        var realtime = new RealtimeClient(device.Api, new ServerTrust())
        {
            KeeperInterval = TimeSpan.FromMilliseconds(200),
            HandlerOverride = () => _factory.Server.CreateHandler()
        };
        realtime.Configure(_factory.Server.BaseAddress);
        return realtime;
    }

    private async Task<AuthResponse> LoginAsync(string username)
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("curl/8.5.0");
        using var response = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(username, ClientDevice.Password));
        response.EnsureSuccessStatusCode();
        return await InfernoServerFactory.ReadJsonAsync<AuthResponse>(response);
    }
}

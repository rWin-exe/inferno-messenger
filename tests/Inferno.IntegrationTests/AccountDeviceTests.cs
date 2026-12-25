using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Client.Services;
using Inferno.Server.Data;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// "Geräte und Anmeldungen" between real clients and the real server: one
/// list of encryption devices and sign-ins, and removal that signs a device
/// out at once and revokes its keys.
/// </summary>
public sealed class AccountDeviceTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private readonly InfernoServerFactory _factory = new(new Dictionary<string, string?>
    {
        // Several devices sign in from one address.
        ["Inferno:RateLimits:AuthPermit"] = "1000"
    });

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Removing_another_device_signs_it_out_at_once_and_revokes_its_keys()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        using var tablet = await ClientDevice.SignInAsync(_factory, "anna");
        var tabletDevice = tablet.E2ee.DeviceId!.Value;
        await using var tabletHub = new HubParticipant(_factory, tablet.Session.AccessToken!, HttpTransportType.WebSockets);
        var tabletClosed = tabletHub.ExpectClosed();
        await tabletHub.StartAsync();
        await using var phoneHub = new HubParticipant(_factory, phone.Session.AccessToken!, HttpTransportType.WebSockets);
        await phoneHub.StartAsync();

        await phone.Api.RemoveAccountDeviceAsync(new RemoveAccountDeviceRequest(DeviceId: tabletDevice));

        // Its access token fails from the next request on, its refresh
        // token is dead, its realtime connection is closed.
        using var tabletClient = _factory.CreateClientWithToken(tablet.Session.AccessToken!);
        Assert.Equal(HttpStatusCode.Unauthorized, (await tabletClient.GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(tablet.Session.RefreshToken!)).StatusCode);
        await tabletClosed.Task.WaitAsync(Patience);

        // Its keys are revoked: it gets nothing encrypted any more.
        var keys = await phone.Api.GetUserDeviceKeysAsync(phone.UserId);
        Assert.NotNull(Assert.Single(keys, key => key.DeviceId == tabletDevice).RevokedAt);
        Assert.DoesNotContain(await phone.Api.GetMyDeviceKeysAsync(), key => key.DeviceId == tabletDevice);
        Assert.DoesNotContain(await phone.Api.GetAccountDevicesAsync(), row => row.DeviceId == tabletDevice);

        // The device that removed it goes on.
        Assert.Equal(HubConnectionState.Connected, phoneHub.State);
        Assert.Equal(phone.UserId, (await phone.Api.GetMeAsync()).Id);
    }

    [Fact]
    public async Task The_list_shows_devices_with_their_sign_ins_and_sign_ins_without_a_device()
    {
        var registration = await _factory.RegisterFirstAdminAsync("anna");
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        using var tablet = await ClientDevice.SignInAsync(_factory, "anna");
        using var laptop = await ClientDevice.SignInAsync(_factory, "anna");
        var script = await LoginAsync("anna", "curl/8.5.0");

        // The laptop signs out: its device stays, its sign-in ends.
        await laptop.Api.LogoutAsync();

        var rows = await phone.Api.GetAccountDevicesAsync();
        Assert.Equal(5, rows.Count);

        var own = rows[0];
        Assert.True(own.IsCurrent);
        Assert.Equal(phone.E2ee.DeviceId, own.DeviceId);
        Assert.Equal(phone.Session.SessionId, own.SessionId);
        Assert.True(own.IsConfirmed);
        Assert.NotNull(own.SessionLastSeenAt);

        var waiting = Assert.Single(rows, row => row.DeviceId == tablet.E2ee.DeviceId);
        Assert.False(waiting.IsConfirmed);
        Assert.False(waiting.IsCurrent);
        Assert.Equal(tablet.Session.SessionId, waiting.SessionId);

        var signedOut = Assert.Single(rows, row => row.DeviceId == laptop.E2ee.DeviceId);
        Assert.Null(signedOut.SessionId);
        Assert.Null(signedOut.SessionLastSeenAt);

        var withoutDevice = Assert.Single(rows, row => row.SessionId == script.SessionId);
        Assert.Null(withoutDevice.DeviceId);
        Assert.Equal("curl 8.5.0", withoutDevice.Name);
        Assert.False(withoutDevice.IsConfirmed);
        Assert.False(withoutDevice.IsCurrent);

        // The registration signed in too, with a client that named itself
        // nowhere: listed, without a name.
        var registered = Assert.Single(rows, row => row.SessionId == registration.SessionId);
        Assert.Null(registered.DeviceId);
        Assert.Equal(string.Empty, registered.Name);

        // Asked by the script, its own row is the current one.
        using var scriptClient = _factory.CreateClientWithToken(script.AccessToken);
        var seenByScript = await scriptClient.GetFromJsonAsync<AccountDeviceDto[]>("/api/account/devices");
        Assert.True(Assert.Single(seenByScript!, row => row.IsCurrent).SessionId == script.SessionId);

        // Confirmed by the phone, the tablet's row says so.
        await PairAsync(phone, tablet);
        Assert.True(Assert.Single(
            await phone.Api.GetAccountDevicesAsync(),
            row => row.DeviceId == tablet.E2ee.DeviceId).IsConfirmed);
    }

    [Fact]
    public async Task The_own_device_and_sign_in_are_not_removed_here()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");

        var ownDevice = await Assert.ThrowsAsync<ApiException>(() =>
            phone.Api.RemoveAccountDeviceAsync(new RemoveAccountDeviceRequest(DeviceId: phone.E2ee.DeviceId)));
        Assert.Equal("device_is_current", ownDevice.Code);
        var ownSession = await Assert.ThrowsAsync<ApiException>(() =>
            phone.Api.RemoveAccountDeviceAsync(new RemoveAccountDeviceRequest(SessionId: phone.Session.SessionId)));
        Assert.Equal("device_is_current", ownSession.Code);

        Assert.Equal("device_remove_invalid", (await Assert.ThrowsAsync<ApiException>(() =>
            phone.Api.RemoveAccountDeviceAsync(new RemoveAccountDeviceRequest()))).Code);
        Assert.Equal("device_remove_invalid", (await Assert.ThrowsAsync<ApiException>(() =>
            phone.Api.RemoveAccountDeviceAsync(new RemoveAccountDeviceRequest(Guid.NewGuid(), Guid.NewGuid())))).Code);
        var unknownDevice = await Assert.ThrowsAsync<ApiException>(() =>
            phone.Api.RemoveAccountDeviceAsync(new RemoveAccountDeviceRequest(DeviceId: Guid.NewGuid())));
        Assert.Equal(("device_not_found", 404), (unknownDevice.Code, unknownDevice.StatusCode));
        var unknownSession = await Assert.ThrowsAsync<ApiException>(() =>
            phone.Api.RemoveAccountDeviceAsync(new RemoveAccountDeviceRequest(SessionId: Guid.NewGuid())));
        Assert.Equal(("session_not_found", 404), (unknownSession.Code, unknownSession.StatusCode));

        // Nothing of it ended the phone's own sign-in.
        Assert.Equal(phone.UserId, (await phone.Api.GetMeAsync()).Id);
        Assert.Contains(await phone.Api.GetMyDeviceKeysAsync(), key => key.DeviceId == phone.E2ee.DeviceId);
    }

    [Fact]
    public async Task Removing_a_sign_in_takes_the_device_only_it_used_along()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        using var stranger = await ClientDevice.SignInAsync(_factory, "anna");
        var script = await LoginAsync("anna", "curl/8.5.0");
        var strangerDevice = stranger.E2ee.DeviceId!.Value;

        // "Not me" on the stranger's sign-in: the device it registered goes too.
        await phone.Api.RemoveAccountDeviceAsync(new RemoveAccountDeviceRequest(SessionId: stranger.Session.SessionId));
        var rows = await phone.Api.GetAccountDevicesAsync();
        Assert.DoesNotContain(rows, row => row.DeviceId == strangerDevice || row.SessionId == stranger.Session.SessionId);
        Assert.NotNull(Assert.Single(
            await phone.Api.GetUserDeviceKeysAsync(phone.UserId),
            key => key.DeviceId == strangerDevice).RevokedAt);

        // What the notices asked about is settled; one notice says what happened.
        var notices = await phone.Api.GetSecurityNoticesAsync();
        Assert.DoesNotContain(notices, notice =>
            (notice.Kind == SecurityNoticeKinds.SignedIn && notice.SubjectId == stranger.Session.SessionId) ||
            (notice.Kind == SecurityNoticeKinds.DeviceKeyAdded && notice.SubjectId == strangerDevice));
        var removed = Assert.Single(notices, notice => notice.Kind == SecurityNoticeKinds.DeviceRemoved);
        Assert.Equal(strangerDevice, removed.SubjectId);
        Assert.Equal(phone.Session.SessionId, removed.ActorSessionId);

        // A sign-in without a device is just signed out.
        await phone.Api.RemoveAccountDeviceAsync(new RemoveAccountDeviceRequest(SessionId: script.SessionId));
        using var scriptClient = _factory.CreateClientWithToken(script.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await scriptClient.GetAsync("/api/me")).StatusCode);
        Assert.Equal(
            [phone.Session.SessionId!.Value, admin.SessionId],
            (await phone.Api.GetAccountDevicesAsync()).Select(row => row.SessionId!.Value));

        // Another account's sign-in is not found for this one.
        var bert = await LoginAsync("bert", "curl/8.5.0");
        Assert.Equal("session_not_found", (await Assert.ThrowsAsync<ApiException>(() =>
            phone.Api.RemoveAccountDeviceAsync(new RemoveAccountDeviceRequest(SessionId: bert.SessionId)))).Code);
    }

    [Fact]
    public async Task Signing_out_ends_the_session()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        using var tablet = await ClientDevice.SignInAsync(_factory, "anna");
        var accessToken = tablet.Session.AccessToken!;
        var refreshToken = tablet.Session.RefreshToken!;

        await tablet.Api.LogoutAsync();

        using var tabletClient = _factory.CreateClientWithToken(accessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await tabletClient.GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(refreshToken)).StatusCode);
        Assert.Null(Assert.Single(
            await phone.Api.GetAccountDevicesAsync(),
            row => row.DeviceId == tablet.E2ee.DeviceId).SessionId);

        // A refresh token presented after the sign-out is no theft: the
        // phone keeps its session.
        Assert.Equal(phone.UserId, (await phone.Api.GetMeAsync()).Id);
    }

    [Fact]
    public async Task Changing_the_password_keeps_the_callers_session_and_ends_the_others()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        using var tablet = await ClientDevice.SignInAsync(_factory, "anna");
        var sessionBefore = phone.Session.SessionId;
        var phoneToken = phone.Session.AccessToken!;
        await using var phoneHub = new HubParticipant(_factory, phoneToken, HttpTransportType.WebSockets);
        var phoneClosed = phoneHub.ExpectClosed();
        await phoneHub.StartAsync();
        await using var tabletHub = new HubParticipant(_factory, tablet.Session.AccessToken!, HttpTransportType.WebSockets);
        var tabletClosed = tabletHub.ExpectClosed();
        await tabletHub.StartAsync();

        await phone.Api.ChangePasswordAsync(ClientDevice.Password, "an-entirely-new-passphrase");

        // The phone: same session, fresh tokens, its connection stays. A
        // copy of its earlier access token is refused at once.
        Assert.Equal(sessionBefore, phone.Session.SessionId);
        Assert.NotEqual(phoneToken, phone.Session.AccessToken);
        Assert.Equal(phone.UserId, (await phone.Api.GetMeAsync()).Id);
        using (var oldTokenClient = _factory.CreateClientWithToken(phoneToken))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await oldTokenClient.GetAsync("/api/me")).StatusCode);
        }

        // The tablet: out at once, everywhere.
        using var tabletClient = _factory.CreateClientWithToken(tablet.Session.AccessToken!);
        Assert.Equal(HttpStatusCode.Unauthorized, (await tabletClient.GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(tablet.Session.RefreshToken!)).StatusCode);
        await tabletClosed.Task.WaitAsync(Patience);
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.False(phoneClosed.Task.IsCompleted);
        Assert.Equal(HubConnectionState.Connected, phoneHub.State);

        // Its device stays in the list, signed out.
        Assert.Null(Assert.Single(
            await phone.Api.GetAccountDevicesAsync(),
            row => row.DeviceId == tablet.E2ee.DeviceId).SessionId);
    }

    [Fact]
    public async Task Only_a_confirmed_device_removes_devices_and_closes_notices()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        using var tablet = await ClientDevice.SignInAsync(_factory, "anna");
        var script = await LoginAsync("anna", "curl/8.5.0");
        var phoneDevice = phone.E2ee.DeviceId!.Value;

        // A sign-in with nothing but the password: it can neither sign out
        // the owner's devices nor close the notice about itself.
        using var scriptClient = _factory.CreateClientWithToken(script.AccessToken);
        using (var removal = await scriptClient.PostAsJsonAsync(
                   "/api/account/devices/remove",
                   new RemoveAccountDeviceRequest(DeviceId: phoneDevice)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, removal.StatusCode);
            Assert.Equal("device_not_confirmed", await TestHttp.ReadErrorCodeAsync(removal));
        }

        var signedIn = Assert.Single(
            await phone.Api.GetSecurityNoticesAsync(),
            item => item.Kind == SecurityNoticeKinds.SignedIn && item.SubjectId == script.SessionId);
        using (var closing = await scriptClient.DeleteAsync($"/api/account/notices/{signedIn.Id}"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, closing.StatusCode);
        }

        // A device that waits for confirmation neither.
        Assert.NotEqual(AccountIdentityStatus.Certified, tablet.E2ee.IdentityStatus);
        Assert.Equal("device_not_confirmed", (await Assert.ThrowsAsync<ApiException>(() =>
            tablet.Api.RemoveAccountDeviceAsync(new RemoveAccountDeviceRequest(DeviceId: phoneDevice)))).Code);
        Assert.Equal("device_not_confirmed", (await Assert.ThrowsAsync<ApiException>(() =>
            tablet.Api.HandleSecurityNoticeAsync(signedIn.Id))).Code);

        // The phone is still there, and the notice waits for it.
        Assert.Equal(phone.UserId, (await phone.Api.GetMeAsync()).Id);
        Assert.Contains(await phone.Api.GetSecurityNoticesAsync(), item => item.Id == signedIn.Id);

        // Once confirmed, the tablet may.
        await PairAsync(phone, tablet);
        await tablet.Api.RemoveAccountDeviceAsync(new RemoveAccountDeviceRequest(SessionId: script.SessionId));
        Assert.DoesNotContain(await phone.Api.GetSecurityNoticesAsync(), item => item.Id == signedIn.Id);
    }

    [Fact]
    public async Task A_sign_in_cannot_pass_for_a_device_whose_keys_it_does_not_hold()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        var script = await LoginAsync("anna", "curl/8.5.0");
        var phoneKey = Assert.Single(await phone.Api.GetMyDeviceKeysAsync(), key => key.DeviceId == phone.E2ee.DeviceId);

        // The phone's keys are public; registering them again from another
        // sign-in, without the phone's signature over that sign-in, is refused.
        var copy = new RegisterDeviceKeyRequest(
            phoneKey.DeviceId,
            phoneKey.Name,
            phoneKey.PublicKey,
            phoneKey.SigningPublicKey,
            phoneKey.KemPublicKey);
        var stranger = E2eeCrypto.GenerateSigningKeyPair();
        using var scriptClient = _factory.CreateClientWithToken(script.AccessToken);
        foreach (var proof in new string?[]
                 {
                     null,
                     SessionBindingCrypto.Sign(stranger.PrivateKey, phone.UserId, phoneKey.DeviceId, script.SessionId),
                     SessionBindingCrypto.Sign(stranger.PrivateKey, phone.UserId, phoneKey.DeviceId, phone.Session.SessionId!.Value)
                 })
        {
            using var response = await scriptClient.PostAsJsonAsync("/api/e2ee/devices", copy with { SessionProof = proof });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("session_proof_invalid", await TestHttp.ReadErrorCodeAsync(response));
        }

        // So the list still shows it apart from the phone, as what it is.
        var rows = await phone.Api.GetAccountDevicesAsync();
        Assert.Equal(phone.Session.SessionId, Assert.Single(rows, row => row.DeviceId == phoneKey.DeviceId).SessionId);
        Assert.Null(Assert.Single(rows, row => row.SessionId == script.SessionId).DeviceId);
    }

    [Fact]
    public async Task A_new_device_sees_only_what_happened_since_and_confirming_it_answers_its_notices()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        var script = await LoginAsync("anna", "curl/8.5.0");

        // The phone has been there for a day; the script signed in an hour
        // before the tablet was added.
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<InfernoDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var dayAgo = DateTimeOffset.UtcNow.AddDays(-1);
            var hourAgo = DateTimeOffset.UtcNow.AddHours(-1);
            await db.DeviceKeys
                .Where(key => key.Id == phone.E2ee.DeviceId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(key => key.CreatedAt, dayAgo));
            await db.SecurityNotices
                .Where(notice => notice.SubjectId == script.SessionId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(notice => notice.CreatedAt, hourAgo));
        }

        using var tablet = await ClientDevice.SignInAsync(_factory, "anna");

        // What happened before the tablet existed is the phone's business.
        Assert.DoesNotContain(await tablet.Api.GetSecurityNoticesAsync(), notice => notice.SubjectId == script.SessionId);
        var onPhone = await phone.Api.GetSecurityNoticesAsync();
        Assert.Contains(onPhone, notice => notice.SubjectId == script.SessionId);

        // The phone is asked about the tablet's sign-in and its device...
        Assert.Equal(
            [SecurityNoticeKinds.DeviceKeyAdded, SecurityNoticeKinds.SignedIn],
            onPhone.Where(notice => notice.ActorSessionId == tablet.Session.SessionId).Select(notice => notice.Kind));

        // ... and confirming the tablet from the phone answers both.
        await PairAsync(phone, tablet);
        var after = await phone.Api.GetSecurityNoticesAsync();
        Assert.DoesNotContain(after, notice => notice.ActorSessionId == tablet.Session.SessionId);
        Assert.Contains(after, notice => notice.SubjectId == script.SessionId);
    }

    /// <summary>The holder confirms the added device by its QR code, as the app does.</summary>
    private static async Task PairAsync(ClientDevice holder, ClientDevice added)
    {
        await holder.E2ee.RefreshAccountIdentityAsync();
        added.E2ee.ShowDevicePairingQr();
        await holder.E2ee.ApproveDeviceByQrAsync(added.E2ee.Pairing.QrText);
        await added.E2ee.TakeIdentityTransfersAsync();
        Assert.Equal(AccountIdentityStatus.Certified, added.E2ee.IdentityStatus);
    }

    private async Task<AuthResponse> LoginAsync(string username, string userAgent)
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        using var response = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(username, ClientDevice.Password));
        response.EnsureSuccessStatusCode();
        return await InfernoServerFactory.ReadJsonAsync<AuthResponse>(response);
    }

    private async Task<HttpResponseMessage> RefreshAsync(string refreshToken)
    {
        using var client = _factory.CreateClient();
        return await client.PostAsJsonAsync("/api/auth/refresh", new RefreshRequest(refreshToken, Guid.NewGuid().ToString("N")));
    }
}

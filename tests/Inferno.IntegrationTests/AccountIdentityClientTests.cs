using System.Net;
using System.Net.Http.Json;
using Inferno.Client.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// The account identity between real client devices: who may replace it,
/// and what a device does when the server names another one than it holds.
/// </summary>
public sealed class AccountIdentityClientTests : IDisposable
{
    private readonly InfernoServerFactory _factory = new(new Dictionary<string, string?>
    {
        // Sign-ins and identity changes of several devices from one address.
        ["Inferno:RateLimits:AuthPermit"] = "1000"
    });

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task A_Session_Alone_Cannot_Replace_The_Account_Identity()
    {
        var anna = await _factory.RegisterFirstAdminAsync("anna");
        using var device = await ClientDevice.SignInAsync(_factory, "anna");
        Assert.Equal(AccountIdentityStatus.Certified, device.E2ee.IdentityStatus);
        var before = await IdentityKeyAsync(device);

        using var http = _factory.CreateClientWithToken(anna.AccessToken);
        var other = AccountIdentityCrypto.Generate();
        var listed = (await device.Api.GetMyDeviceKeysAsync()).Single(key => key.DeviceId == device.E2ee.DeviceId);
        var certificate = AccountIdentityCrypto.CertifyDevice(
            other.PrivateKey, anna.User.Id, listed.DeviceId, listed.PublicKey, listed.SigningPublicKey, listed.KemPublicKey);
        ReplaceAccountIdentityRequest Replace(string password) => new(other.PublicKey, listed.DeviceId, certificate, password);

        using var withoutPassword = await http.PutAsJsonAsync("/api/e2ee/identity", Replace(string.Empty));
        Assert.Equal(HttpStatusCode.BadRequest, withoutPassword.StatusCode);
        Assert.Equal("current_password_invalid", await TestHttp.ReadErrorCodeAsync(withoutPassword));

        using var wrongPassword = await http.PutAsJsonAsync("/api/e2ee/identity", Replace("not-the-password-of-anna"));
        Assert.Equal("current_password_invalid", await TestHttp.ReadErrorCodeAsync(wrongPassword));

        Assert.Equal(before, await IdentityKeyAsync(device));

        using var withPassword = await http.PutAsJsonAsync("/api/e2ee/identity", Replace(ClientDevice.Password));
        Assert.Equal(HttpStatusCode.NoContent, withPassword.StatusCode);
        Assert.Equal(other.PublicKey, await IdentityKeyAsync(device));
    }

    [Fact]
    public async Task A_Device_Keeps_Its_Identity_When_The_Server_Names_Another_And_Can_Put_It_Back()
    {
        var anna = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(anna.AccessToken, "bert");
        using var first = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var held = first.E2ee.AccountIdentityFingerprint;
        Assert.NotNull(held);
        var agreed = await first.E2ee.GetSafetyNumberAsync(bert.UserId);
        Assert.Equal(agreed, await bert.E2ee.GetSafetyNumberAsync(first.UserId));

        // Somebody signs in as Anna on another device and replaces the
        // identity (with the password here; the point is what the first
        // device does about it).
        using var second = await ClientDevice.SignInAsync(_factory, "anna");
        Assert.Equal(AccountIdentityStatus.AwaitingApproval, second.E2ee.IdentityStatus);
        var refused = await Assert.ThrowsAsync<ApiException>(() => second.E2ee.CreateNewAccountIdentityAsync("wrong-password-for-anna"));
        Assert.Equal("current_password_invalid", refused.Code);
        await second.E2ee.CreateNewAccountIdentityAsync(ClientDevice.Password);
        Assert.Equal(AccountIdentityStatus.Certified, second.E2ee.IdentityStatus);

        await first.E2ee.RefreshAccountIdentityAsync();
        Assert.Equal(AccountIdentityStatus.Replaced, first.E2ee.IdentityStatus);
        // What this device holds is still there, and it says what the server names instead.
        Assert.Equal(held, first.E2ee.AccountIdentityFingerprint);
        Assert.Equal(second.E2ee.AccountIdentityFingerprint, first.E2ee.ReplacingIdentityFingerprint);

        // Anna's half of the safety number comes from what her device holds,
        // not from what the server lists for her: she still sees the number
        // she compared, a fresh contact sees another one. They no longer match.
        Assert.Equal(agreed, await first.E2ee.GetSafetyNumberAsync(bert.UserId));
        using var carla = await SignInNewAccountAsync(anna.AccessToken, "carla");
        Assert.NotEqual(
            await first.E2ee.GetSafetyNumberAsync(carla.UserId),
            await carla.E2ee.GetSafetyNumberAsync(first.UserId));

        // "That was not me": back onto the server, with the password.
        await Assert.ThrowsAsync<ApiException>(() => first.E2ee.RestoreAccountIdentityAsync("wrong-password-for-anna"));
        Assert.Equal(AccountIdentityStatus.Replaced, first.E2ee.IdentityStatus);
        await first.E2ee.RestoreAccountIdentityAsync(ClientDevice.Password);
        Assert.Equal(AccountIdentityStatus.Certified, first.E2ee.IdentityStatus);
        Assert.Equal(held, first.E2ee.AccountIdentityFingerprint);
        Assert.Null(first.E2ee.ReplacingIdentityFingerprint);

        // And now the other device is the one whose identity was replaced.
        await second.E2ee.RefreshAccountIdentityAsync();
        Assert.Equal(AccountIdentityStatus.Replaced, second.E2ee.IdentityStatus);
    }

    [Fact]
    public async Task With_Two_Factor_On_Replacing_The_Identity_Takes_A_Code_As_Well()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var first = await ClientDevice.SignInAsync(_factory, "anna");
        using var second = await ClientDevice.SignInAsync(_factory, "anna");
        var setup = await first.Api.SetupTwoFactorAsync(ClientDevice.Password);
        var recoveryCodes = (await first.Api.EnableTwoFactorAsync(
            new OtpNet.Totp(OtpNet.Base32Encoding.ToBytes(setup.Secret)).ComputeTotp())).RecoveryCodes;

        // Somebody with a session and the password, but not the second factor.
        var withoutCode = await Assert.ThrowsAsync<ApiException>(() => second.E2ee.CreateNewAccountIdentityAsync(ClientDevice.Password));
        Assert.Equal("totp_required", withoutCode.Code);
        var wrongCode = await Assert.ThrowsAsync<ApiException>(() => second.E2ee.CreateNewAccountIdentityAsync(ClientDevice.Password, "000000"));
        Assert.Equal("totp_invalid", wrongCode.Code);
        Assert.Equal(AccountIdentityStatus.AwaitingApproval, second.E2ee.IdentityStatus);
        await first.E2ee.RefreshAccountIdentityAsync();
        Assert.Equal(AccountIdentityStatus.Certified, first.E2ee.IdentityStatus);

        // The owner, with a recovery code (an authenticator code counts the same).
        await second.E2ee.CreateNewAccountIdentityAsync(ClientDevice.Password, recoveryCodes[0]);
        Assert.Equal(AccountIdentityStatus.Certified, second.E2ee.IdentityStatus);

        // A recovery code counts once: putting the old identity back takes another one.
        await first.E2ee.RefreshAccountIdentityAsync();
        Assert.Equal(AccountIdentityStatus.Replaced, first.E2ee.IdentityStatus);
        var reused = await Assert.ThrowsAsync<ApiException>(() => first.E2ee.RestoreAccountIdentityAsync(ClientDevice.Password, recoveryCodes[0]));
        Assert.Equal("totp_invalid", reused.Code);
        await first.E2ee.RestoreAccountIdentityAsync(ClientDevice.Password, recoveryCodes[1]);
        Assert.Equal(AccountIdentityStatus.Certified, first.E2ee.IdentityStatus);
    }

    [Fact]
    public async Task The_Owner_Can_Take_On_The_New_Identity_Instead()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var first = await ClientDevice.SignInAsync(_factory, "anna");
        using var second = await ClientDevice.SignInAsync(_factory, "anna");
        await second.E2ee.CreateNewAccountIdentityAsync(ClientDevice.Password);
        await first.E2ee.RefreshAccountIdentityAsync();
        Assert.Equal(AccountIdentityStatus.Replaced, first.E2ee.IdentityStatus);

        // A device that holds an identity does not start a third one.
        await Assert.ThrowsAsync<E2eeException>(() => first.E2ee.CreateNewAccountIdentityAsync(ClientDevice.Password));

        await first.E2ee.AcceptReplacedAccountIdentityAsync();
        Assert.Equal(AccountIdentityStatus.AwaitingApproval, first.E2ee.IdentityStatus);
        Assert.Equal(second.E2ee.AccountIdentityFingerprint, first.E2ee.AccountIdentityFingerprint);

        // The other device confirms it, as for any new device.
        await second.E2ee.RefreshAccountIdentityAsync();
        var waiting = Assert.Single(second.E2ee.DevicesAwaitingApproval);
        Assert.Equal(first.E2ee.DeviceId, waiting.DeviceId);
        first.E2ee.ShowDevicePairingQr();
        await second.E2ee.ApproveDeviceByQrAsync(first.E2ee.Pairing.QrText);
        await first.E2ee.TakeIdentityTransfersAsync();
        Assert.Equal(AccountIdentityStatus.Certified, first.E2ee.IdentityStatus);
    }

    private async Task<ClientDevice> SignInNewAccountAsync(string adminToken, string username)
    {
        await _factory.RegisterInvitedUserAsync(adminToken, username);
        return await ClientDevice.SignInAsync(_factory, username);
    }

    private static async Task<string?> IdentityKeyAsync(ClientDevice device) =>
        (await device.Api.GetMyDeviceKeysAsync())
        .Select(key => key.AccountIdentityKey)
        .FirstOrDefault(key => !string.IsNullOrWhiteSpace(key));
}

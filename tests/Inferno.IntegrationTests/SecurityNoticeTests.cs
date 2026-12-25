using System.Net.Http.Json;
using Microsoft.AspNetCore.Http.Connections;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Inferno.Shared.Realtime;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// The account's other devices hear about changes they did not make: a
/// takeover (new sign-in, a planted encryption key) must not go unnoticed.
/// </summary>
public sealed class SecurityNoticeTests
{
    private const string Password = "a-very-long-test-password";

    [Fact]
    public async Task A_sign_in_elsewhere_is_announced_to_connected_devices()
    {
        await using var factory = new InfernoServerFactory();
        var laptop = await factory.RegisterFirstAdminAsync(password: Password);
        await using var laptopHub = new HubParticipant(factory, laptop.AccessToken, HttpTransportType.WebSockets);
        var notice = laptopHub.Expect<SecurityNoticeDto>(
            RealtimeNames.ClientEvents.SecurityNotice,
            item => item.Kind == SecurityNoticeKinds.SignedIn);
        await laptopHub.StartAsync();

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("curl/8.5.0");
        using var login = await client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest(laptop.User.Username, Password));
        login.EnsureSuccessStatusCode();
        var session = await InfernoServerFactory.ReadJsonAsync<AuthResponse>(login);

        // Kept, about the new session, named after the program, and caused
        // by it: that device does not show it.
        var received = await notice.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SecurityNoticeKinds.SignedIn, received.Kind);
        Assert.True(received.Id > 0);
        Assert.Equal(session.SessionId, received.SubjectId);
        Assert.Equal(session.SessionId, received.ActorSessionId);
        Assert.Equal("curl 8.5.0", received.Detail);
    }

    [Fact]
    public async Task A_new_encryption_device_and_its_removal_are_announced()
    {
        await using var factory = new InfernoServerFactory();
        var user = await factory.RegisterFirstAdminAsync(password: Password);
        await using var hub = new HubParticipant(factory, user.AccessToken, HttpTransportType.WebSockets);
        var added = hub.Expect<SecurityNoticeDto>(
            RealtimeNames.ClientEvents.SecurityNotice,
            item => item.Kind == SecurityNoticeKinds.DeviceKeyAdded && item.Detail == "Unknown tablet");
        var removed = hub.Expect<SecurityNoticeDto>(
            RealtimeNames.ClientEvents.SecurityNotice,
            item => item.Kind == SecurityNoticeKinds.DeviceRemoved);
        await hub.StartAsync();

        // The owner's own device, confirmed by the account identity: only
        // such a device removes others.
        using var client = factory.CreateClientWithToken(user.AccessToken);
        (await client.PostAsJsonAsync(
            "/api/e2ee/devices",
            TestDevices.Request(
                user.User.Id,
                user.SessionId,
                Guid.NewGuid(),
                "Laptop",
                E2eeCrypto.GenerateKeyPair().PublicKey,
                E2eeCrypto.GenerateSigningKeyPair()))).EnsureSuccessStatusCode();

        // The tablet signs in and registers its encryption key.
        using var anonymous = factory.CreateClient();
        using var login = await anonymous.PostAsJsonAsync("/api/auth/login", new LoginRequest(user.User.Username, Password));
        var tablet = await InfernoServerFactory.ReadJsonAsync<AuthResponse>(login);
        using var tabletClient = factory.CreateClientWithToken(tablet.AccessToken);
        var deviceId = Guid.NewGuid();
        var request = TestDevices.Request(
            user.User.Id,
            tablet.SessionId,
            deviceId,
            "Unknown tablet",
            E2eeCrypto.GenerateKeyPair().PublicKey,
            E2eeCrypto.GenerateSigningKeyPair());
        (await tabletClient.PostAsJsonAsync("/api/e2ee/devices", request)).EnsureSuccessStatusCode();
        // Registering the same device again (every start) is not news.
        (await tabletClient.PostAsJsonAsync("/api/e2ee/devices", request)).EnsureSuccessStatusCode();

        (await client.PostAsJsonAsync("/api/account/devices/remove", new RemoveAccountDeviceRequest(DeviceId: deviceId)))
            .EnsureSuccessStatusCode();

        var addedNotice = await added.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(deviceId, addedNotice.SubjectId);
        Assert.Equal("Unknown tablet", addedNotice.Detail);
        Assert.Equal(tablet.SessionId, addedNotice.ActorSessionId);
        var removedNotice = await removed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(deviceId, removedNotice.SubjectId);
        Assert.Equal("Unknown tablet", removedNotice.Detail);
        Assert.Equal(user.SessionId, removedNotice.ActorSessionId);
    }
}

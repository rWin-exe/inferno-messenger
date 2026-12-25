using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.IntegrationTests;

public sealed class SessionManagementTests
{
    private const string Password = "a-very-long-test-password";

    [Fact]
    public async Task Signing_out_other_devices_ends_their_sessions_and_keeps_the_callers()
    {
        await using var factory = new InfernoServerFactory();
        var laptop = await factory.RegisterFirstAdminAsync(password: Password);
        var phone = await LoginAsync(factory, laptop.User.Username, Password);

        await using var phoneHub = new HubParticipant(factory, phone.AccessToken, HttpTransportType.WebSockets);
        var phoneClosed = phoneHub.ExpectClosed();
        await phoneHub.StartAsync();
        await using var laptopHub = new HubParticipant(factory, laptop.AccessToken, HttpTransportType.WebSockets);
        var laptopClosed = laptopHub.ExpectClosed();
        await laptopHub.StartAsync();

        using var laptopClient = factory.CreateClientWithToken(laptop.AccessToken);
        using var wrong = await laptopClient.PostAsJsonAsync(
            "/api/me/sessions/revoke",
            new SignOutOtherSessionsRequest("not-the-password"));
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal("current_password_invalid", await TestHttp.ReadErrorCodeAsync(wrong));

        using var reset = await laptopClient.PostAsJsonAsync(
            "/api/me/sessions/revoke",
            new SignOutOtherSessionsRequest(Password));
        reset.EnsureSuccessStatusCode();
        var fresh = await InfernoServerFactory.ReadJsonAsync<AuthResponse>(reset);

        // The other device is out at once: its access token, its refresh
        // token and its live connection.
        using var phoneClient = factory.CreateClientWithToken(phone.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await phoneClient.GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(factory, phone.RefreshToken)).StatusCode);
        await phoneClosed.Task.WaitAsync(TimeSpan.FromSeconds(15));

        // The caller keeps its session: the same one with fresh tokens, and
        // its live connection stays. A copy of its earlier access token is
        // refused at once.
        Assert.Equal(laptop.SessionId, fresh.SessionId);
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.False(laptopClosed.Task.IsCompleted);
        Assert.Equal(HubConnectionState.Connected, laptopHub.State);
        Assert.Equal(HttpStatusCode.Unauthorized, (await laptopClient.GetAsync("/api/me")).StatusCode);
        using var freshClient = factory.CreateClientWithToken(fresh.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await freshClient.GetAsync("/api/me")).StatusCode);

        // Its old refresh token was replaced, and presenting it is no theft:
        // the new one still works afterwards.
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(factory, laptop.RefreshToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(factory, fresh.RefreshToken)).StatusCode);
    }

    [Fact]
    public async Task Changing_the_password_requires_the_current_one_and_replaces_it()
    {
        await using var factory = new InfernoServerFactory();
        var user = await factory.RegisterFirstAdminAsync(password: Password);
        using var client = factory.CreateClientWithToken(user.AccessToken);

        using var wrong = await client.PostAsJsonAsync(
            "/api/me/password",
            new ChangePasswordRequest("wrong-password-123", "a-brand-new-passphrase"));
        Assert.Equal("current_password_invalid", await TestHttp.ReadErrorCodeAsync(wrong));

        using var weak = await client.PostAsJsonAsync(
            "/api/me/password",
            new ChangePasswordRequest(Password, "short"));
        Assert.Equal("invalid_password", await TestHttp.ReadErrorCodeAsync(weak));

        using var changed = await client.PostAsJsonAsync(
            "/api/me/password",
            new ChangePasswordRequest(Password, "a-brand-new-passphrase"));
        changed.EnsureSuccessStatusCode();

        using var anonymous = factory.CreateClient();
        using var oldLogin = await anonymous.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest(user.User.Username, Password));
        Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);
        await LoginAsync(factory, user.User.Username, "a-brand-new-passphrase");
    }

    [Fact]
    public async Task An_admin_can_reset_a_members_lost_password()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync(password: Password);
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "forgetful", Password);
        await Task.Delay(TimeSpan.FromSeconds(1.1));

        using var adminClient = factory.CreateClientWithToken(admin.AccessToken);
        using var reset = await adminClient.PostAsJsonAsync(
            $"/api/admin/users/{member.User.Id}/password-reset",
            new ResetPasswordRequest());
        reset.EnsureSuccessStatusCode();
        var temporary = (await InfernoServerFactory.ReadJsonAsync<ResetPasswordResponse>(reset)).TemporaryPassword;
        Assert.True(temporary.Length >= 20);

        // The member's existing session and old password are gone.
        using var memberClient = factory.CreateClientWithToken(member.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await memberClient.GetAsync("/api/me")).StatusCode);
        using var anonymous = factory.CreateClient();
        using var oldLogin = await anonymous.PostAsJsonAsync("/api/auth/login", new LoginRequest("forgetful", Password));
        Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);

        // The temporary password works once and asks for a new one.
        var signedIn = await LoginAsync(factory, "forgetful", temporary);
        Assert.True(signedIn.User.MustChangePassword);
        using var client = factory.CreateClientWithToken(signedIn.AccessToken);
        (await client.PostAsJsonAsync(
            "/api/me/password",
            new ChangePasswordRequest(temporary, "my-own-new-passphrase"))).EnsureSuccessStatusCode();
        Assert.False((await LoginAsync(factory, "forgetful", "my-own-new-passphrase")).User.MustChangePassword);

        // Nobody resets an administrator through the API, not even another admin.
        using var adminReset = await adminClient.PostAsJsonAsync(
            $"/api/admin/users/{admin.User.Id}/password-reset",
            new ResetPasswordRequest());
        Assert.Equal(HttpStatusCode.BadRequest, adminReset.StatusCode);
        // Members cannot reach the endpoint at all.
        var memberSession = await LoginAsync(factory, "forgetful", "my-own-new-passphrase");
        using var asMember = factory.CreateClientWithToken(memberSession.AccessToken);
        using var forbidden = await asMember.PostAsJsonAsync(
            $"/api/admin/users/{admin.User.Id}/password-reset",
            new ResetPasswordRequest());
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    private static async Task<AuthResponse> LoginAsync(InfernoServerFactory factory, string username, string password)
    {
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(username, password));
        response.EnsureSuccessStatusCode();
        return await InfernoServerFactory.ReadJsonAsync<AuthResponse>(response);
    }

    private static async Task<HttpResponseMessage> RefreshAsync(InfernoServerFactory factory, string refreshToken)
    {
        using var client = factory.CreateClient();
        return await client.PostAsJsonAsync("/api/auth/refresh", new RefreshRequest(refreshToken, Guid.NewGuid().ToString("N")));
    }
}

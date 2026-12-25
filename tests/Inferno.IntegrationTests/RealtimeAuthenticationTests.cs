using System.Net.Http.Json;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// The realtime connection is authenticated only as long as an access token
/// is: the one it was opened with, or a newer one the client handed in.
/// </summary>
public sealed class RealtimeAuthenticationTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task A_connection_ends_when_its_token_has_run_out_without_renewal()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var registry = factory.Services.GetRequiredService<HubConnectionRegistry>();

        await using var hub = new HubParticipant(factory, admin.AccessToken);
        var closed = hub.ExpectClosed();
        await hub.StartAsync();

        DateTimeOffset? until = await RegisteredUntilAsync(registry, hub);
        Assert.InRange(
            (until.Value - admin.AccessTokenExpiresAt).Duration(),
            TimeSpan.Zero,
            TimeSpan.FromSeconds(2));

        // Still inside its lifetime: nothing happens.
        Assert.Equal(0, registry.AbortExpired(until.Value - TimeSpan.FromSeconds(1)));
        Assert.Equal(HubConnectionState.Connected, hub.State);

        Assert.Equal(1, registry.AbortExpired(until.Value + TimeSpan.FromSeconds(1)));
        await closed.Task.WaitAsync(Patience);
    }

    [Fact]
    public async Task A_connection_renewed_with_a_fresh_token_lives_on()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var registry = factory.Services.GetRequiredService<HubConnectionRegistry>();

        await using var hub = new HubParticipant(factory, admin.AccessToken);
        await hub.StartAsync();
        var before = await RegisteredUntilAsync(registry, hub);

        // Token lifetimes are whole seconds; make sure the next one ends later.
        await Task.Delay(TimeSpan.FromSeconds(2.2));
        var fresh = await RefreshAsync(factory, admin.RefreshToken);
        await hub.SendAsync(RealtimeNames.HubMethods.RenewAuthentication, fresh.AccessToken);

        var after = registry.AuthenticatedUntil(hub.ConnectionId!)!.Value;
        Assert.True(after >= before + TimeSpan.FromSeconds(2), $"{before:O} -> {after:O}");

        // The old token's expiry has passed, the renewed one has not.
        Assert.Equal(0, registry.AbortExpired(before + TimeSpan.FromSeconds(1)));
        Assert.Equal(HubConnectionState.Connected, hub.State);

        // An older token handed in late does not shorten it again.
        await hub.SendAsync(RealtimeNames.HubMethods.RenewAuthentication, admin.AccessToken);
        Assert.Equal(after, registry.AuthenticatedUntil(hub.ConnectionId!));
    }

    [Fact]
    public async Task A_connection_cannot_be_renewed_with_a_foreign_or_broken_token()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var other = await factory.RegisterInvitedUserAsync(admin.AccessToken, "brynhild");
        var registry = factory.Services.GetRequiredService<HubConnectionRegistry>();

        await using var hub = new HubParticipant(factory, admin.AccessToken);
        await hub.StartAsync();
        DateTimeOffset? before = await RegisteredUntilAsync(registry, hub);

        await Task.Delay(TimeSpan.FromSeconds(1.2));
        var foreign = await RefreshAsync(factory, other.RefreshToken);

        await Assert.ThrowsAsync<HubException>(() =>
            hub.SendAsync(RealtimeNames.HubMethods.RenewAuthentication, foreign.AccessToken));
        await Assert.ThrowsAsync<HubException>(() =>
            hub.SendAsync(RealtimeNames.HubMethods.RenewAuthentication, "not-a-token"));
        await Assert.ThrowsAsync<HubException>(() =>
            hub.SendAsync(RealtimeNames.HubMethods.RenewAuthentication, admin.AccessToken[..^3] + "abc"));

        Assert.Equal(before, registry.AuthenticatedUntil(hub.ConnectionId!));
        Assert.Equal(HubConnectionState.Connected, hub.State);
    }

    [Fact]
    public async Task A_connection_renews_only_with_a_token_of_its_own_session_and_ends_with_it()
    {
        await using var factory = new InfernoServerFactory();
        var laptop = await factory.RegisterFirstAdminAsync();
        var phone = await LoginAsync(factory, "founder");

        await using var hub = new HubParticipant(factory, laptop.AccessToken);
        var closed = hub.ExpectClosed();
        await hub.StartAsync();

        // Another sign-in of the same account does not carry this connection.
        await Assert.ThrowsAsync<HubException>(() =>
            hub.SendAsync(RealtimeNames.HubMethods.RenewAuthentication, phone.AccessToken));
        Assert.Equal(HubConnectionState.Connected, hub.State);

        // Signing out from the phone ends only the phone's session.
        using (var anonymous = factory.CreateClient())
        {
            (await anonymous.PostAsJsonAsync("/api/auth/logout", new LogoutRequest(phone.RefreshToken))).EnsureSuccessStatusCode();
        }

        Assert.Equal(HubConnectionState.Connected, hub.State);

        // The laptop signs out: its connection is closed with its session.
        using (var anonymous = factory.CreateClient())
        {
            (await anonymous.PostAsJsonAsync("/api/auth/logout", new LogoutRequest(laptop.RefreshToken))).EnsureSuccessStatusCode();
        }

        await closed.Task.WaitAsync(Patience);
    }

    /// <summary>
    /// The client's start returns after the handshake, while the server is
    /// still in OnConnectedAsync; the registration follows a moment later.
    /// </summary>
    private static async Task<DateTimeOffset> RegisteredUntilAsync(HubConnectionRegistry registry, HubParticipant hub)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (true)
        {
            if (registry.AuthenticatedUntil(hub.ConnectionId!) is { } until)
            {
                return until;
            }

            Assert.True(DateTime.UtcNow < deadline, "The connection was never registered with its token's expiry.");
            await Task.Delay(25);
        }
    }

    private static async Task<AuthResponse> LoginAsync(InfernoServerFactory factory, string username)
    {
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(username, "a-very-long-test-password"));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<AuthResponse> RefreshAsync(InfernoServerFactory factory, string refreshToken)
    {
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/auth/refresh", new RefreshRequest(refreshToken, Guid.NewGuid().ToString("N")));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }
}

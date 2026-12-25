using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Inferno.Server.Auth;
using Inferno.Server.Data;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Sign-in, session revocation and account recovery against the real server.
/// </summary>
public sealed class AuthHardeningTests
{
    private const string Password = "a-very-long-test-password";
    private const string NewPassword = "another-long-test-password";

    [Fact]
    public async Task An_overlong_user_name_is_refused_before_anything_is_counted_or_hashed()
    {
        await using var factory = new InfernoServerFactory();
        await factory.RegisterFirstAdminAsync(password: Password);
        using var client = factory.CreateClient();
        var throttle = factory.Services.GetRequiredService<LoginThrottle>();
        var name = new string('a', 200_000);

        for (var attempt = 0; attempt < LoginThrottle.MaxFailures; attempt++)
        {
            using var response = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(name, Password));
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("invalid_credentials", await TestHttp.ReadErrorCodeAsync(response));
        }

        // None of them reached the throttle (or the password hash).
        Assert.False(throttle.IsThrottled(name, "127.0.0.1"));
    }

    [Fact]
    public async Task A_sign_in_checked_against_the_old_password_does_not_complete_after_the_password_changed()
    {
        var hasher = new PausingHasher();
        await using var factory = new InfernoServerFactory(configureServices: services =>
        {
            services.RemoveAll<IPasswordHasher>();
            services.AddSingleton<IPasswordHasher>(hasher);
        });
        var admin = await factory.RegisterFirstAdminAsync(password: Password);
        using var anonymous = factory.CreateClient();
        using var owner = factory.CreateClientWithToken(admin.AccessToken);

        // Someone who knows the current password has a sign-in in flight:
        // the password is verified, the session not yet issued.
        var pause = hasher.PauseAfterNextVerification();
        var signIn = anonymous.PostAsJsonAsync("/api/auth/login", new LoginRequest("founder", Password));
        await pause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // The owner changes the password; every session that exists is revoked.
        using var change = await owner.PostAsJsonAsync(
            "/api/me/password",
            new ChangePasswordRequest(Password, NewPassword));
        Assert.Equal(HttpStatusCode.OK, change.StatusCode);

        pause.Release.SetResult();
        using var late = await signIn;

        // A session issued now would have outlived the change.
        Assert.Equal(HttpStatusCode.Unauthorized, late.StatusCode);
        Assert.Equal("invalid_credentials", await TestHttp.ReadErrorCodeAsync(late));

        using var withNewPassword = await anonymous.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest("founder", NewPassword));
        Assert.Equal(HttpStatusCode.OK, withNewPassword.StatusCode);
    }

    [Fact]
    public async Task A_connection_accepted_before_its_session_ended_cannot_finish_its_handshake_afterwards()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync(password: Password);
        using var anonymous = factory.CreateClient();
        using var login = await anonymous.PostAsJsonAsync("/api/auth/login", new LoginRequest("founder", Password));
        var phone = await InfernoServerFactory.ReadJsonAsync<AuthResponse>(login);

        // The holder of an access token copied from the phone opens the
        // WebSocket (the token is checked now) and holds the SignalR
        // handshake back.
        using var thief = await ConnectWithoutHandshakeAsync(factory, phone.AccessToken);

        // The owner changes the password on the laptop: the phone's session ends.
        using var owner = factory.CreateClientWithToken(admin.AccessToken);
        using var change = await owner.PostAsJsonAsync(
            "/api/me/password",
            new ChangePasswordRequest(Password, NewPassword));
        Assert.Equal(HttpStatusCode.OK, change.StatusCode);

        // Completing the handshake after the session ended must not register
        // the connection: nothing aborts it later, and it would keep
        // receiving every room, whisper and presence event.
        await SendTextAsync(thief, "{\"protocol\":\"json\",\"version\":1}\u001e");
        var received = await ReadUntilClosedAsync(thief, TimeSpan.FromSeconds(10));

        Assert.DoesNotContain(RealtimeNames.ClientEvents.PresenceSnapshot, received, StringComparison.Ordinal);
        Assert.NotEqual(WebSocketState.Open, thief.State);
    }

    [Fact]
    public async Task A_current_session_still_completes_the_handshake()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync(password: Password);

        using var socket = await ConnectWithoutHandshakeAsync(factory, admin.AccessToken);
        await SendTextAsync(socket, "{\"protocol\":\"json\",\"version\":1}\u001e");
        var received = await ReadUntilAsync(
            socket,
            text => text.Contains(RealtimeNames.ClientEvents.PresenceSnapshot, StringComparison.Ordinal),
            TimeSpan.FromSeconds(10));

        Assert.Contains(RealtimeNames.ClientEvents.PresenceSnapshot, received, StringComparison.Ordinal);
    }

    [Fact]
    public async Task After_a_password_change_the_other_sessions_are_refused_and_the_callers_goes_on()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync(password: Password);
        using var anonymous = factory.CreateClient();
        using var login = await anonymous.PostAsJsonAsync("/api/auth/login", new LoginRequest("founder", Password));
        var phone = await InfernoServerFactory.ReadJsonAsync<AuthResponse>(login);
        using var before = factory.CreateClientWithToken(admin.AccessToken);

        using var change = await before.PostAsJsonAsync(
            "/api/me/password",
            new ChangePasswordRequest(Password, NewPassword));
        var session = await InfernoServerFactory.ReadJsonAsync<AuthResponse>(change);

        // Also when the tokens were issued within the same second: the
        // phone's session has ended, whatever its token's age.
        using var phoneClient = factory.CreateClientWithToken(phone.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await phoneClient.GetAsync("/api/me")).StatusCode);

        // The caller's session goes on with the new token; a copy of its
        // earlier one is refused, also when both were issued in the same
        // second.
        Assert.Equal(admin.SessionId, session.SessionId);
        Assert.Equal(HttpStatusCode.Unauthorized, (await before.GetAsync("/api/me")).StatusCode);
        using var after = factory.CreateClientWithToken(session.AccessToken);
        using var current = await after.GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);

        await using var hub = new HubParticipant(factory, session.AccessToken);
        var snapshot = hub.Expect<PresenceSnapshotDto>(RealtimeNames.ClientEvents.PresenceSnapshot);
        await hub.StartAsync();
        await snapshot.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task The_current_password_cannot_be_kept_as_the_new_one()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync(password: Password);
        using var client = factory.CreateClientWithToken(admin.AccessToken);

        using var response = await client.PostAsJsonAsync(
            "/api/me/password",
            new ChangePasswordRequest(Password, Password));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("password_unchanged", await TestHttp.ReadErrorCodeAsync(response));
    }

    [Fact]
    public async Task An_administrator_reset_removes_the_accounts_passkeys()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync(password: Password);
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "member", Password);
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<InfernoDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.Passkeys.Add(new PasskeyCredential
            {
                Id = Guid.NewGuid(),
                UserId = member.User.Id,
                CredentialId = [1, 2, 3, 4],
                PublicKey = [5, 6, 7, 8],
                Nickname = "Planted",
                Transports = string.Empty,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var adminClient = factory.CreateClientWithToken(admin.AccessToken);
        using var reset = await adminClient.PostAsJsonAsync(
            $"/api/admin/users/{member.User.Id}/password-reset",
            new ResetPasswordRequest());
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);

        // A passkey signs in without password or second factor: one that
        // somebody else added would have survived the reset.
        await using var check = await dbFactory.CreateDbContextAsync();
        Assert.False(await check.Passkeys.AnyAsync(passkey => passkey.UserId == member.User.Id));
    }

    [Fact]
    public async Task Error_responses_carry_the_security_headers()
    {
        await using var factory = new InfernoServerFactory();
        await factory.RegisterFirstAdminAsync(password: Password);
        using var client = factory.CreateClient();

        using var response = await client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest("founder", "not-the-password"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
    }

    private static async Task<WebSocket> ConnectWithoutHandshakeAsync(InfernoServerFactory factory, string accessToken)
    {
        var client = factory.Server.CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            request.Headers.Authorization = $"Bearer {accessToken}";
            request.Headers[Inferno.Shared.InfernoInfo.ProtocolHeader] = InfernoServerFactory.ProtocolValue;
        };
        var uri = new UriBuilder(factory.Server.BaseAddress) { Scheme = "ws", Path = RealtimeNames.HubPath }.Uri;
        return await client.ConnectAsync(uri, CancellationToken.None);
    }

    private static Task SendTextAsync(WebSocket socket, string text) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);

    private static Task<string> ReadUntilClosedAsync(WebSocket socket, TimeSpan timeout) =>
        ReadUntilAsync(socket, _ => false, timeout);

    /// <summary>Everything the server sent until the socket closed, <paramref name="done"/> matched or the time ran out.</summary>
    private static async Task<string> ReadUntilAsync(WebSocket socket, Func<string, bool> done, TimeSpan timeout)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        var received = new StringBuilder();
        var buffer = new byte[16 * 1024];
        try
        {
            while (socket.State == WebSocketState.Open && !done(received.ToString()))
            {
                var result = await socket.ReceiveAsync(buffer, cancellation.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                received.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or IOException)
        {
            // Aborted by the server, or nothing more within the time.
        }

        return received.ToString();
    }

    /// <summary>The real hasher, able to hold one request right after its password was verified.</summary>
    private sealed class PausingHasher : IPasswordHasher
    {
        private readonly Argon2PasswordHasher _inner = new();
        private Pause? _pause;

        public string DummyHash => _inner.DummyHash;

        public Pause PauseAfterNextVerification()
        {
            var pause = new Pause();
            _pause = pause;
            return pause;
        }

        public string Hash(string password) => _inner.Hash(password);

        public PasswordVerificationResult Verify(string password, string storedHash) =>
            _inner.Verify(password, storedHash);

        public Task<string> HashAsync(string password, CancellationToken cancellationToken) =>
            _inner.HashAsync(password, cancellationToken);

        public async Task<PasswordVerificationResult> VerifyAsync(
            string password,
            string storedHash,
            CancellationToken cancellationToken)
        {
            var result = await _inner.VerifyAsync(password, storedHash, cancellationToken);
            if (Interlocked.Exchange(ref _pause, null) is { } pause)
            {
                pause.Reached.TrySetResult();
                await pause.Release.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            }

            return result;
        }

        public sealed class Pause
        {
            public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}

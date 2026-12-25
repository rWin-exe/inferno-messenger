using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.IntegrationTests;

public sealed class AuthAndAuthorizationTests
{
    [Fact]
    public async Task The_first_registered_account_becomes_admin()
    {
        await using var factory = new InfernoServerFactory();

        var auth = await factory.RegisterFirstAdminAsync();

        Assert.Equal(InfernoRoles.Admin, auth.User.Role);
        Assert.False(string.IsNullOrWhiteSpace(auth.AccessToken));
        Assert.False(string.IsNullOrWhiteSpace(auth.RefreshToken));
        Assert.True(auth.AccessTokenExpiresAt > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task The_first_account_needs_the_setup_code_from_the_server_log()
    {
        await using var factory = new InfernoServerFactory();
        using var client = factory.CreateClient();
        var info = await InfernoServerFactory.ReadJsonAsync<ServerInfoDto>(await client.GetAsync("/api/server/info"));
        Assert.True(info.SetupRequired);

        // Whoever reaches a new server first does not become its
        // administrator: neither without a code nor with a guessed one,
        // open registration or not.
        foreach (var code in new string?[] { null, "", "AAAA-BBBB-CCCC-DDDD" })
        {
            using var refused = await client.PostAsJsonAsync(
                "/api/auth/register",
                new RegisterRequest("intruder", "Intruder", "a-very-long-test-password", code));
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("setup_code_invalid", await TestHttp.ReadErrorCodeAsync(refused));
        }

        // The operator, with the code from the log, in any case and without dashes.
        var setupCode = factory.Services.GetRequiredService<Inferno.Server.Auth.SetupCode>().EnsureLogged();

        // Also in a private file of the data directory, for a log that hides warnings.
        var codeFile = Path.Combine(factory.DataDirectory, Inferno.Server.Auth.SetupCode.FileName);
        Assert.Equal(setupCode, File.ReadAllText(codeFile).Trim());
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(codeFile));
        }

        using var accepted = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest("operator", "Operator", "a-very-long-test-password", setupCode.Replace("-", string.Empty).ToLowerInvariant()));
        accepted.EnsureSuccessStatusCode();
        var admin = await InfernoServerFactory.ReadJsonAsync<AuthResponse>(accepted);
        Assert.Equal(InfernoRoles.Admin, admin.User.Role);
        Assert.False(File.Exists(codeFile));

        // Spent: it does not make a second administrator.
        using var again = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest("second", "Second", "a-very-long-test-password", setupCode));
        Assert.Equal(HttpStatusCode.Forbidden, again.StatusCode);
        Assert.NotEqual("setup_code_invalid", await TestHttp.ReadErrorCodeAsync(again));
    }

    [Fact]
    public async Task Registration_without_an_invite_is_refused_once_setup_is_done()
    {
        await using var factory = new InfernoServerFactory();
        await factory.RegisterFirstAdminAsync();

        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest("latecomer", "Late Comer", "a-very-long-test-password", null));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("invite_required", await TestHttp.ReadErrorCodeAsync(response));
    }

    [Fact]
    public async Task An_invited_user_registers_as_a_plain_member()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();

        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "squire");

        Assert.Equal(InfernoRoles.Member, member.User.Role);
    }

    [Fact]
    public async Task Login_with_a_wrong_password_returns_401_without_leaking_which_field_failed()
    {
        await using var factory = new InfernoServerFactory();
        await factory.RegisterFirstAdminAsync("founder", "a-very-long-test-password");

        using var client = factory.CreateClient();
        using var wrongPassword = await client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest("founder", "the-wrong-long-password"));
        using var unknownUser = await client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest("nobody", "a-very-long-test-password"));

        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknownUser.StatusCode);
        Assert.Equal("invalid_credentials", await TestHttp.ReadErrorCodeAsync(wrongPassword));
        Assert.Equal("invalid_credentials", await TestHttp.ReadErrorCodeAsync(unknownUser));
    }

    [Fact]
    public async Task Password_guesses_against_one_account_are_throttled_across_networks()
    {
        // The per-network limit is raised so only the per-account throttle
        // can stop the guesses.
        await using var factory = new InfernoServerFactory(new Dictionary<string, string?>
        {
            ["Inferno:RateLimits:AuthPermit"] = "1000"
        });
        await factory.RegisterFirstAdminAsync("founder", "a-very-long-test-password");
        using var client = factory.CreateClient();

        for (var attempt = 0; attempt < 10; attempt++)
        {
            using var wrong = await client.PostAsJsonAsync(
                "/api/auth/login",
                new LoginRequest("founder", $"wrong-password-{attempt:D4}"));
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        // Even the right password is refused for now; the response does not
        // reveal whether it was right.
        using var throttled = await client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest("founder", "a-very-long-test-password"));
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
        Assert.Equal("login_throttled", await TestHttp.ReadErrorCodeAsync(throttled));

        // A name that does not exist behaves the same, so the throttle does
        // not tell which accounts exist.
        for (var attempt = 0; attempt < 10; attempt++)
        {
            using var ghost = await client.PostAsJsonAsync(
                "/api/auth/login",
                new LoginRequest("nobody-here", $"wrong-password-{attempt:D4}"));
            Assert.Equal(HttpStatusCode.Unauthorized, ghost.StatusCode);
        }

        using var ghostThrottled = await client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest("nobody-here", "a-very-long-test-password"));
        Assert.Equal("login_throttled", await TestHttp.ReadErrorCodeAsync(ghostThrottled));
    }

    [Fact]
    public async Task Login_with_the_correct_password_issues_a_usable_token()
    {
        await using var factory = new InfernoServerFactory();
        await factory.RegisterFirstAdminAsync("founder", "a-very-long-test-password");

        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest("founder", "a-very-long-test-password"));
        response.EnsureSuccessStatusCode();
        var auth = await InfernoServerFactory.ReadJsonAsync<AuthResponse>(response);

        using var authorized = factory.CreateClientWithToken(auth.AccessToken);
        using var channels = await authorized.GetAsync("/api/channels");

        Assert.Equal(HttpStatusCode.OK, channels.StatusCode);
    }

    [Fact]
    public async Task Refresh_rotates_the_token_and_a_replayed_refresh_token_is_rejected()
    {
        await using var factory = new InfernoServerFactory();
        var auth = await factory.RegisterFirstAdminAsync();

        using var client = factory.CreateClient();
        using var firstRefresh = await client.PostAsJsonAsync(
            "/api/auth/refresh",
            new RefreshRequest(auth.RefreshToken, Guid.NewGuid().ToString("N")));
        firstRefresh.EnsureSuccessStatusCode();
        var rotated = await InfernoServerFactory.ReadJsonAsync<AuthResponse>(firstRefresh);

        Assert.NotEqual(auth.RefreshToken, rotated.RefreshToken);

        using var replay = await client.PostAsJsonAsync(
            "/api/auth/refresh",
            new RefreshRequest(auth.RefreshToken, Guid.NewGuid().ToString("N")));

        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal("invalid_refresh_token", await TestHttp.ReadErrorCodeAsync(replay));
    }

    [Fact]
    public async Task Concurrent_refresh_of_the_same_token_issues_only_one_session()
    {
        await using var factory = new InfernoServerFactory();
        var auth = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClient();

        using var first = client.PostAsJsonAsync(
            "/api/auth/refresh",
            new RefreshRequest(auth.RefreshToken, Guid.NewGuid().ToString("N")));
        using var second = client.PostAsJsonAsync(
            "/api/auth/refresh",
            new RefreshRequest(auth.RefreshToken, Guid.NewGuid().ToString("N")));
        var responses = await Task.WhenAll(first, second);

        Assert.Equal(1, responses.Count(response => response.IsSuccessStatusCode));
        Assert.Contains(responses, response => response.StatusCode == HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_client_that_lost_the_refresh_answer_can_retry_with_the_same_attempt()
    {
        await using var factory = new InfernoServerFactory();
        var auth = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClient();
        var attempt = NewAttempt();

        // The server rotates, but the answer never reaches the client.
        using var lost = await RefreshAsync(client, auth.RefreshToken, attempt);
        lost.EnsureSuccessStatusCode();
        var lostSession = await InfernoServerFactory.ReadJsonAsync<AuthResponse>(lost);

        using var retried = await RefreshAsync(client, auth.RefreshToken, attempt);
        retried.EnsureSuccessStatusCode();
        var session = await InfernoServerFactory.ReadJsonAsync<AuthResponse>(retried);

        // The undelivered token is retired; the account's session lives on.
        Assert.NotEqual(lostSession.RefreshToken, session.RefreshToken);
        using var superseded = await RefreshAsync(client, lostSession.RefreshToken, NewAttempt());
        Assert.Equal(HttpStatusCode.Unauthorized, superseded.StatusCode);
        using var next = await RefreshAsync(client, session.RefreshToken, NewAttempt());
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
    }

    [Fact]
    public async Task Replaying_a_rotated_token_without_its_attempt_ends_every_session()
    {
        await using var factory = new InfernoServerFactory();
        var auth = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClient();

        using var rotated = await RefreshAsync(client, auth.RefreshToken, NewAttempt());
        rotated.EnsureSuccessStatusCode();
        var session = await InfernoServerFactory.ReadJsonAsync<AuthResponse>(rotated);

        using var replay = await RefreshAsync(client, auth.RefreshToken, NewAttempt());
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        using var afterTheft = await RefreshAsync(client, session.RefreshToken, NewAttempt());
        Assert.Equal(HttpStatusCode.Unauthorized, afterTheft.StatusCode);
    }

    [Fact]
    public async Task Once_the_successor_was_used_even_the_original_attempt_counts_as_theft()
    {
        await using var factory = new InfernoServerFactory();
        var auth = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClient();
        var attempt = NewAttempt();

        using var first = await RefreshAsync(client, auth.RefreshToken, attempt);
        var second = await InfernoServerFactory.ReadJsonAsync<AuthResponse>(first);
        using var used = await RefreshAsync(client, second.RefreshToken, NewAttempt());
        used.EnsureSuccessStatusCode();
        var third = await InfernoServerFactory.ReadJsonAsync<AuthResponse>(used);

        using var replay = await RefreshAsync(client, auth.RefreshToken, attempt);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        using var afterTheft = await RefreshAsync(client, third.RefreshToken, NewAttempt());
        Assert.Equal(HttpStatusCode.Unauthorized, afterTheft.StatusCode);
    }

    [Fact]
    public async Task Detecting_a_stolen_refresh_token_also_ends_access_tokens_and_live_connections()
    {
        await using var factory = new InfernoServerFactory();
        var victim = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClient();

        // The thief rotates the stolen token first and connects.
        using var stolen = await RefreshAsync(client, victim.RefreshToken, NewAttempt());
        var thief = await InfernoServerFactory.ReadJsonAsync<AuthResponse>(stolen);
        await using var thiefHub = new HubParticipant(factory, thief.AccessToken);
        var closed = thiefHub.ExpectClosed();
        await thiefHub.StartAsync();

        // The victim's own refresh reveals the theft.
        using var replay = await RefreshAsync(client, victim.RefreshToken, NewAttempt());
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        using var thiefClient = factory.CreateClientWithToken(thief.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await thiefClient.GetAsync("/api/channels")).StatusCode);
        using var victimClient = factory.CreateClientWithToken(victim.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await victimClient.GetAsync("/api/channels")).StatusCode);

        // Signing in again works: the revocation covers tokens issued until then.
        await Task.Delay(TimeSpan.FromMilliseconds(1100));
        using var login = await client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest("founder", "a-very-long-test-password"));
        login.EnsureSuccessStatusCode();
        var fresh = await InfernoServerFactory.ReadJsonAsync<AuthResponse>(login);
        using var freshClient = factory.CreateClientWithToken(fresh.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await freshClient.GetAsync("/api/channels")).StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("too-short")]
    public async Task A_refresh_that_names_no_valid_attempt_is_refused_and_leaves_the_token_alone(string? attemptId)
    {
        await using var factory = new InfernoServerFactory();
        var auth = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClient();

        using var refused = await client.PostAsJsonAsync(
            "/api/auth/refresh",
            new { refreshToken = auth.RefreshToken, attemptId });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("refresh_attempt_invalid", await refused.Content.ReadAsStringAsync());

        // Not a replay: the token still rotates normally.
        using var rotated = await RefreshAsync(client, auth.RefreshToken, NewAttempt());
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
    }

    private static string NewAttempt() => $"attempt-{Guid.NewGuid():N}";

    private static Task<HttpResponseMessage> RefreshAsync(HttpClient client, string refreshToken, string attemptId) =>
        client.PostAsJsonAsync("/api/auth/refresh", new RefreshRequest(refreshToken, attemptId));

    [Fact]
    public async Task A_member_cannot_reach_admin_endpoints_but_an_admin_can()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        var member = await factory.RegisterInvitedUserAsync(admin.AccessToken, "squire");

        using var memberClient = factory.CreateClientWithToken(member.AccessToken);
        using var memberUsers = await memberClient.GetAsync("/api/admin/users");
        using var memberRoom = await memberClient.PostAsJsonAsync(
            "/api/admin/channels",
            new CreateChannelRequest("sneaky-room", "nope"));

        Assert.Equal(HttpStatusCode.Forbidden, memberUsers.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, memberRoom.StatusCode);

        using var adminClient = factory.CreateClientWithToken(admin.AccessToken);
        var created = await TestHttp.CreateRoomAsync(adminClient, "raid-night");

        Assert.Equal("raid-night", created.Name);

        var channels = await TestHttp.GetChannelsAsync(adminClient);
        Assert.Contains(channels, channel => channel.Id == created.Id);

        // The member can see the new public room, just not administer it.
        var memberChannels = await TestHttp.GetChannelsAsync(memberClient);
        Assert.Contains(memberChannels, channel => channel.Id == created.Id);
    }

    [Fact]
    public async Task Default_rooms_are_seeded_on_first_start()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();

        using var client = factory.CreateClientWithToken(admin.AccessToken);
        var channels = await TestHttp.GetChannelsAsync(client);

        Assert.Equal(3, channels.Length);
    }
}

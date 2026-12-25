using Inferno.Client.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// The app and a notification quick reply share one stored refresh token.
/// Whoever rotates it second must use the newer one, never the spent one.
/// </summary>
public sealed class SessionTokenCoordinationTests
{
    private static readonly Uri Server = new("https://chat.example.com:5443/");
    private static readonly DateTimeOffset Now = new(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid SignIn = Guid.NewGuid();

    [Fact]
    public void A_stored_token_rotated_later_for_the_same_account_is_newer()
    {
        var stored = Stored("rt-2", Now.AddDays(30).AddMinutes(5));

        Assert.True(stored.IsNewerThan("rt-1", Now.AddDays(30), Server, "alice", SignIn));
    }

    [Theory]
    [InlineData("rt-1", 0, "alice", "https://chat.example.com:5443/")] // same token
    [InlineData("rt-1", -5, "alice", "https://chat.example.com:5443/")] // older file
    [InlineData("rt-0", 5, "bob", "https://chat.example.com:5443/")] // other account
    [InlineData("rt-0", 5, "alice", "https://other.example.com/")] // other server
    public void Anything_else_is_not_adopted(string memoryToken, int storedMinutesLater, string username, string server)
    {
        var stored = Stored("rt-1", Now.AddDays(30).AddMinutes(storedMinutesLater));

        Assert.False(stored.IsNewerThan(memoryToken, Now.AddDays(30), new Uri(server), username, SignIn));
    }

    [Fact]
    public void A_newer_token_of_another_sign_in_of_the_account_is_not_adopted()
    {
        var stored = Stored("rt-2", Now.AddDays(30).AddMinutes(5));

        Assert.False(stored.IsNewerThan("rt-1", Now.AddDays(30), Server, "alice", Guid.NewGuid()));
        Assert.False(stored.IsNewerThan("rt-1", Now.AddDays(30), Server, "alice", null));
    }

    [Fact]
    public void The_stored_session_keeps_its_sign_in()
    {
        var session = new AppSession();
        session.Set(Auth("rt-1"), Info(), Server, null);

        Assert.Equal(session.SessionId, session.CreatePersistedSession().SessionId);
        Assert.Equal(SignIn, session.SessionId);
    }

    [Fact]
    public void A_refresh_answer_for_a_signed_out_session_is_dropped()
    {
        var session = new AppSession();
        session.Set(Auth("rt-1"), Info(), Server, null);
        var generation = session.Generation;

        session.Clear();

        Assert.False(session.TryUpdateAuth(Auth("rt-2"), generation));
        Assert.False(session.IsAuthenticated);
    }

    [Fact]
    public void A_refresh_answer_for_a_replaced_session_is_dropped()
    {
        var session = new AppSession();
        session.Set(Auth("rt-1"), Info(), Server, null);
        var generation = session.Generation;

        session.Set(Auth("other-account"), Info(), Server, null);

        Assert.False(session.TryUpdateAuth(Auth("rt-2"), generation));
        Assert.Equal("other-account", session.RefreshToken);
    }

    [Fact]
    public void Adopting_a_rotated_token_keeps_the_rest_of_the_session()
    {
        var session = new AppSession();
        session.Set(Auth("rt-1"), Info(), Server, null);
        var generation = session.Generation;

        session.AdoptRefreshToken("rt-2", Now.AddDays(31));

        Assert.Equal("rt-2", session.RefreshToken);
        Assert.Equal(Now.AddDays(31), session.RefreshTokenExpiresAt);
        Assert.Equal("access", session.AccessToken);
        Assert.Equal(generation, session.Generation);
        Assert.Equal(Now.AddDays(31), session.CreatePersistedSession().RefreshTokenExpiresAt);
    }

    private static PersistedSession Stored(string token, DateTimeOffset expires) => new()
    {
        ServerUrl = "https://chat.example.com:5443",
        Username = "alice",
        RefreshToken = token,
        RefreshTokenExpiresAt = expires,
        SessionId = SignIn
    };

    private static AuthResponse Auth(string refreshToken) => new(
        "access",
        Now.AddMinutes(15),
        refreshToken,
        Now.AddDays(30),
        new UserDto(Guid.NewGuid(), "alice", "Alice", "member", "#ffffff", string.Empty, Now, false),
        SignIn);

    private static ServerInfoDto Info() => new(
        "Inferno", "0.0.0", InfernoInfo.ProtocolVersion, false, true, false, null, 5444, 32, Now, InfernoLimits.Default);
}

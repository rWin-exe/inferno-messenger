using System.Security.Claims;
using Inferno.Client.Services;
using Inferno.Server.Auth;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Xunit;

namespace Inferno.Tests;

public sealed class RealtimeAuthenticationTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Only_Connections_Whose_Token_Ran_Out_Are_Closed()
    {
        var registry = new HubConnectionRegistry();
        var user = Guid.NewGuid();
        var session = Guid.NewGuid();
        var expired = new FakeConnection("expired");
        var valid = new FakeConnection("valid");
        var untracked = new FakeConnection("untracked");
        registry.Register(user, session, expired, Noon);
        registry.Register(user, session, valid, Noon.AddMinutes(10));
        registry.Register(user, session, untracked);

        Assert.Equal(1, registry.AbortExpired(Noon.AddMinutes(5)));

        Assert.True(expired.Aborted);
        Assert.False(valid.Aborted);
        Assert.False(untracked.Aborted);
        Assert.Equal(2, registry.CountForUser(user));
    }

    [Fact]
    public void A_Renewal_Extends_And_Never_Shortens()
    {
        var registry = new HubConnectionRegistry();
        var user = Guid.NewGuid();
        var session = Guid.NewGuid();
        var connection = new FakeConnection("a");
        registry.Register(user, session, connection, Noon);

        Assert.True(registry.Renew("a", user, session, Noon.AddMinutes(15)));
        Assert.Equal(Noon.AddMinutes(15), registry.AuthenticatedUntil("a"));

        Assert.True(registry.Renew("a", user, session, Noon.AddMinutes(3)));
        Assert.Equal(Noon.AddMinutes(15), registry.AuthenticatedUntil("a"));

        Assert.Equal(0, registry.AbortExpired(Noon.AddMinutes(5)));
        Assert.False(connection.Aborted);
    }

    [Fact]
    public void A_Renewal_For_Another_Account_Session_Or_An_Unknown_Connection_Is_Refused()
    {
        var registry = new HubConnectionRegistry();
        var user = Guid.NewGuid();
        var session = Guid.NewGuid();
        registry.Register(user, session, new FakeConnection("a"), Noon);

        Assert.False(registry.Renew("a", Guid.NewGuid(), session, Noon.AddMinutes(15)));
        Assert.False(registry.Renew("a", user, Guid.NewGuid(), Noon.AddMinutes(15)));
        Assert.False(registry.Renew("gone", user, session, Noon.AddMinutes(15)));
        Assert.Equal(Noon, registry.AuthenticatedUntil("a"));
    }

    [Fact]
    public void Ending_A_Session_Closes_Its_Connections_And_No_Other()
    {
        var registry = new HubConnectionRegistry();
        var user = Guid.NewGuid();
        var laptop = Guid.NewGuid();
        var phone = Guid.NewGuid();
        var laptopConnection = new FakeConnection("laptop");
        var phoneConnection = new FakeConnection("phone");
        var phoneAgain = new FakeConnection("phone-2");
        registry.Register(user, laptop, laptopConnection, Noon);
        registry.Register(user, phone, phoneConnection, Noon);
        registry.Register(user, phone, phoneAgain, Noon);

        Assert.Equal(2, registry.AbortSession(phone));
        Assert.True(phoneConnection.Aborted);
        Assert.True(phoneAgain.Aborted);
        Assert.False(laptopConnection.Aborted);

        // Everyone but the caller's session ("sign out other devices").
        var tablet = new FakeConnection("tablet");
        registry.Register(user, Guid.NewGuid(), tablet, Noon);
        Assert.Equal(1, registry.AbortUser(user, exceptSessionId: laptop));
        Assert.True(tablet.Aborted);
        Assert.False(laptopConnection.Aborted);
        Assert.Equal(1, registry.CountForUser(user));
    }

    [Fact]
    public void A_Token_Is_Read_With_Its_Owner_Session_And_Expiry()
    {
        var clock = new TestClock(Noon);
        var service = NewTokenService(clock, out _);
        var user = NewUser();
        var sessionId = Guid.NewGuid();

        var (token, expiresAt) = service.CreateAccessToken(user, sessionId);
        var read = service.Read(token);

        Assert.NotNull(read);
        Assert.Equal(user.Id, read.UserId);
        Assert.Equal(sessionId, read.SessionId);
        Assert.Equal(expiresAt, read.ExpiresAt);
    }

    [Fact]
    public void An_Expired_Tampered_Or_Foreign_Token_Is_Not_Read()
    {
        var clock = new TestClock(Noon);
        var service = NewTokenService(clock, out _);
        var other = NewTokenService(clock, out _);
        var user = NewUser();
        var (token, _) = service.CreateAccessToken(user, Guid.NewGuid());

        Assert.Null(service.Read("not-a-token"));
        Assert.Null(service.Read(token[..^4] + "AAAA"));
        Assert.Null(other.Read(token));

        clock.Advance(TimeSpan.FromMinutes(16));
        Assert.Null(service.Read(token));
    }

    [Fact]
    public void Reconnect_Attempts_Back_Off_And_Stay_Bounded()
    {
        var delays = Enumerable.Range(0, 40).Select(RealtimeClient.RetryDelay).ToArray();

        Assert.True(delays[0] >= TimeSpan.FromSeconds(1));
        Assert.Equal(delays.OrderBy(x => x), delays);
        Assert.True(delays[^1] <= TimeSpan.FromSeconds(30));
        Assert.Equal(delays[^1], RealtimeClient.RetryDelay(int.MaxValue));
        Assert.Equal(delays[0], RealtimeClient.RetryDelay(-1));
    }

    private static JwtTokenService NewTokenService(TimeProvider clock, out byte[] key)
    {
        key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(64);
        return new JwtTokenService(key, new AuthOptions { AccessTokenMinutes = 15 }, clock);
    }

    private static User NewUser() => new()
    {
        Id = Guid.NewGuid(),
        Username = "thor",
        DisplayName = "Thor",
        PasswordHash = "irrelevant",
        Role = InfernoRoles.Member,
        Accent = "#F2A65A",
        CreatedAt = Noon,
        LastSeenAt = Noon
    };

    private sealed class FakeConnection(string id) : HubCallerContext
    {
        public bool Aborted { get; private set; }

        public override string ConnectionId => id;

        public override string? UserIdentifier => null;

        public override ClaimsPrincipal? User => null;

        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();

        public override IFeatureCollection Features { get; } = new FeatureCollection();

        public override CancellationToken ConnectionAborted => CancellationToken.None;

        public override void Abort() => Aborted = true;
    }
}

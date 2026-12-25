using System.IdentityModel.Tokens.Jwt;
using Microsoft.IdentityModel.Tokens;
using Inferno.Server.Auth;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Shared;
using Xunit;

namespace Inferno.Tests;

public sealed class TokenTests
{
    [Fact]
    public void AccessToken_CanBeValidated_AndContainsRole()
    {
        var key = new byte[64];
        System.Security.Cryptography.RandomNumberGenerator.Fill(key);
        var service = new JwtTokenService(
            key,
            new AuthOptions { AccessTokenMinutes = 15 },
            TimeProvider.System);

        var user = new User
        {
            Id = Guid.NewGuid(),
            Username = "thor",
            DisplayName = "Thor",
            PasswordHash = "irrelevant",
            Role = InfernoRoles.Admin,
            Accent = "#F2A65A",
            CreatedAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow
        };

        var sessionId = Guid.NewGuid();
        var (token, expiresAt) = service.CreateAccessToken(user, sessionId);
        Assert.True(expiresAt > DateTimeOffset.UtcNow);

        var parameters = JwtTokenService.CreateValidationParameters(key);
        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
        var principal = handler.ValidateToken(token, parameters, out var validatedToken);

        Assert.NotNull(validatedToken);
        Assert.Equal(user.Id.ToString(), principal.FindFirst("sub")?.Value);
        Assert.Equal(InfernoRoles.Admin, principal.FindFirst("role")?.Value);
        Assert.Equal("thor", principal.FindFirst("unique_name")?.Value);

        // Every request checks the session the token names.
        Assert.Equal(user.Id, principal.UserId);
        Assert.Equal(sessionId, principal.SessionId);
    }

    [Fact]
    public void AccessToken_WithWrongKey_Fails()
    {
        var service = new JwtTokenService(
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(64),
            new AuthOptions(),
            TimeProvider.System);
        var user = new User
        {
            Id = Guid.NewGuid(),
            Username = "thor",
            DisplayName = "Thor",
            PasswordHash = "irrelevant",
            Role = InfernoRoles.Member,
            Accent = "#F2A65A",
            CreatedAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow
        };

        var (token, _) = service.CreateAccessToken(user, Guid.NewGuid());
        var parameters = JwtTokenService.CreateValidationParameters(
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(64));

        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
        Assert.Throws<SecurityTokenSignatureKeyNotFoundException>(() =>
            handler.ValidateToken(token, parameters, out _));
    }

    [Fact]
    public void InviteCode_HasExpectedShape()
    {
        var code = SecureTokens.CreateInviteCode();
        Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}$", code);
        Assert.NotEqual(code, SecureTokens.CreateInviteCode());
    }

    [Theory]
    [InlineData("Inferno/0.1.0", "Inferno 0.1.0")]
    [InlineData("curl/8.5.0", "curl 8.5.0")]
    [InlineData("  python-requests/2.31.0 extra", "python-requests 2.31.0")]
    [InlineData("Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36", "Mozilla 5.0")]
    [InlineData("SomeTool", "SomeTool")]
    [InlineData("(no product) curl/8.5.0", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void A_session_is_named_after_the_product_its_client_names(string? userAgent, string expected)
    {
        Assert.Equal(expected, ClientNames.FromUserAgent(userAgent));
    }

    [Fact]
    public void A_session_name_is_cut_to_what_the_list_shows()
    {
        var name = ClientNames.FromUserAgent(new string('a', 200) + "/1.0");

        Assert.Equal(ClientNames.MaxLength, name.Length);
    }
}

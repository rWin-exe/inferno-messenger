using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.IdentityModel.Tokens;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Shared;

namespace Inferno.Server.Auth;

public sealed class JwtTokenService
{
    private readonly byte[] _key;
    private readonly AuthOptions _options;
    private readonly TimeProvider _timeProvider;

    public JwtTokenService(byte[] key, AuthOptions options, TimeProvider timeProvider)
    {
        _key = key;
        _options = options;
        _timeProvider = timeProvider;
    }

    /// <param name="sessionId">
    /// The session the token belongs to (<see cref="UserSession"/>): every
    /// request checks that it is still active, so ending it ends the token.
    /// </param>
    /// <param name="notBefore">
    /// The session's <see cref="UserSession.TokensNotBefore"/>. A token
    /// issued in the second of that cut-off starts at the cut-off, at most a
    /// second ahead and well inside the validation's clock skew.
    /// </param>
    public (string Token, DateTimeOffset ExpiresAt) CreateAccessToken(User user, Guid sessionId, DateTimeOffset? notBefore = null)
    {
        var now = _timeProvider.GetUtcNow();
        var expires = now.AddMinutes(Math.Clamp(_options.AccessTokenMinutes, 5, 120));
        var start = notBefore is { } cutOff && cutOff > now ? cutOff : now;

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.Sid, sessionId.ToString()),
            new(JwtRegisteredClaimNames.UniqueName, user.Username),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new("role", user.Role),
            new("display_name", user.DisplayName),
            new("accent", user.Accent)
        };

        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(_key),
            SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: AuthRules.Issuer,
            audience: AuthRules.Audience,
            claims: claims,
            notBefore: start.UtcDateTime,
            expires: expires.UtcDateTime,
            signingCredentials: credentials);

        return (new JwtSecurityTokenHandler().WriteToken(token), expires);
    }

    /// <summary>
    /// Checks an access token the way the bearer handler does and returns
    /// whose it is and how long it is valid, or null. The lifetime is
    /// measured on this server's clock.
    /// </summary>
    public AccessTokenInfo? Read(string token)
    {
        try
        {
            var parameters = CreateValidationParameters(_key);
            parameters.ValidateLifetime = false;
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            var principal = handler.ValidateToken(token, parameters, out var validated);
            if (validated is not JwtSecurityToken jwt ||
                principal.UserId is not { } userId ||
                principal.SessionId is not { } sessionId)
            {
                return null;
            }

            var now = _timeProvider.GetUtcNow().UtcDateTime;
            if (jwt.ValidFrom > now + parameters.ClockSkew || jwt.ValidTo < now - parameters.ClockSkew)
            {
                return null;
            }

            return new AccessTokenInfo(
                userId,
                sessionId,
                jwt.ValidFrom,
                new DateTimeOffset(DateTime.SpecifyKind(jwt.ValidTo, DateTimeKind.Utc)));
        }
        catch (Exception exception) when (exception is SecurityTokenException or ArgumentException)
        {
            return null;
        }
    }

    public static TokenValidationParameters CreateValidationParameters(byte[] key) => new()
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(key),
        ValidateIssuer = true,
        ValidIssuer = AuthRules.Issuer,
        ValidateAudience = true,
        ValidAudience = AuthRules.Audience,
        ValidateLifetime = true,
        ClockSkew = TimeSpan.FromSeconds(30),
        NameClaimType = JwtRegisteredClaimNames.UniqueName,
        RoleClaimType = "role"
    };
}

/// <summary>What an access token says once its signature has been checked.</summary>
public sealed record AccessTokenInfo(Guid UserId, Guid SessionId, DateTime NotBefore, DateTimeOffset ExpiresAt);

/// <summary>The claims Inferno puts into its access tokens, as C# 14 extension properties.</summary>
public static class UserClaims
{
    extension(ClaimsPrincipal principal)
    {
        /// <summary>The account from the token's <c>sub</c> claim, or null for an anonymous caller.</summary>
        public Guid? UserId =>
            Guid.TryParse(
                principal.FindFirstValue(JwtRegisteredClaimNames.Sub) ??
                principal.FindFirstValue(ClaimTypes.NameIdentifier),
                out var id)
                ? id
                : null;

        /// <summary>
        /// The session the token was issued for (its <c>sid</c> claim), or
        /// null when the claim is missing or malformed. Requests are only
        /// accepted while it is active.
        /// </summary>
        public Guid? SessionId =>
            Guid.TryParse(principal.FindFirstValue(JwtRegisteredClaimNames.Sid), out var id) ? id : null;

        /// <summary>
        /// The role. It is re-read from the database when the token is
        /// validated, so a demotion takes effect even for an older token.
        /// </summary>
        public string Role => principal.FindFirstValue("role") ?? InfernoRoles.Member;

        /// <summary>The token's "not before" time, or null when the claim is missing or malformed.</summary>
        public DateTime? TokenNotBefore =>
            long.TryParse(
                principal.FindFirstValue(JwtRegisteredClaimNames.Nbf),
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
                : null;

        /// <summary>The token's expiry, or null when the claim is missing or malformed.</summary>
        public DateTimeOffset? TokenExpiresAt =>
            long.TryParse(
                principal.FindFirstValue(JwtRegisteredClaimNames.Exp),
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : null;
    }
}

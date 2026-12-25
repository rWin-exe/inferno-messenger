namespace Inferno.Shared.Contracts;

public sealed record RegisterRequest(
    string Username,
    string DisplayName,
    string Password,
    string? InviteCode);

public sealed record LoginRequest(string Username, string Password, string? TotpCode = null);

/// <param name="RefreshToken">The refresh token to rotate.</param>
/// <param name="AttemptId">
/// Random ID of this refresh, kept when the client retries the same token
/// after losing the answer. Only with the same ID does the server reissue a
/// token it already rotated, instead of treating the repeat as theft.
/// </param>
public sealed record RefreshRequest(string RefreshToken, string AttemptId);

public sealed record LogoutRequest(string RefreshToken);

/// <param name="SessionId">
/// The sign-in these tokens belong to ("sid"). It stays the same across
/// refreshes; the device list marks it as this device, and the device does
/// not show the security notices it caused itself.
/// </param>
public sealed record AuthResponse(
    string AccessToken,
    DateTimeOffset AccessTokenExpiresAt,
    string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAt,
    UserDto User,
    Guid SessionId);

public sealed record UserDto(
    Guid Id,
    string Username,
    string DisplayName,
    string Role,
    string Accent,
    string Status,
    DateTimeOffset CreatedAt,
    bool TwoFactorEnabled,
    bool MustChangePassword = false);

public sealed record UpdateProfileRequest(string DisplayName, string Status);

/// <summary>
/// Changes the password. Every other sign-in of the account ends; the
/// caller's keeps going with fresh tokens, its realtime connections stay.
/// </summary>
public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

/// <summary>Ends every other sign-in of the account; the caller's keeps going with fresh tokens.</summary>
public sealed record SignOutOtherSessionsRequest(string CurrentPassword);

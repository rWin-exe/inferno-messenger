namespace Inferno.Client.Services;

public sealed class PersistedSession
{
    public string ServerUrl { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;

    /// <summary>
    /// Expiry of <see cref="RefreshToken"/>. The server sets it to "now plus
    /// lifetime" on every rotation, so a later value marks a newer token. Lets
    /// one part of the app (e.g. a notification quick reply) tell that another
    /// part already rotated the stored token.
    /// </summary>
    public DateTimeOffset RefreshTokenExpiresAt { get; set; }

    /// <summary>
    /// The server's ID of the sign-in <see cref="RefreshToken"/> belongs to:
    /// it outlives every rotation, and the restored app is the same device
    /// in the account's device list as before the restart.
    /// </summary>
    public Guid SessionId { get; set; }

    public string? CertificateFingerprint { get; set; }

    /// <summary>
    /// Whether this stored session holds a newer refresh token of the same
    /// sign-in than the one in memory, i.e. someone else rotated it. A token
    /// of another sign-in of the account (one made after signing out) is
    /// not taken over: it belongs to another row of the device list.
    /// </summary>
    public bool IsNewerThan(
        string? refreshToken,
        DateTimeOffset refreshTokenExpiresAt,
        Uri? serverUri,
        string? username,
        Guid? sessionId) =>
        RefreshTokenExpiresAt > refreshTokenExpiresAt &&
        SessionId != Guid.Empty &&
        SessionId == sessionId &&
        !string.IsNullOrWhiteSpace(RefreshToken) &&
        !string.Equals(RefreshToken, refreshToken, StringComparison.Ordinal) &&
        serverUri is not null &&
        string.Equals(ServerUrl, serverUri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Username, username, StringComparison.OrdinalIgnoreCase);
}

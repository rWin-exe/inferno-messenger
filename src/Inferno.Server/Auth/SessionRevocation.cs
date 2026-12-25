using Microsoft.EntityFrameworkCore;
using Inferno.Server.Data;

namespace Inferno.Server.Auth;

/// <summary>
/// Ends sessions in the database: the session rows and the refresh tokens
/// they hold. Their access tokens fail from the next request on (each one
/// checks its session), and no refresh brings them back. Closing their
/// realtime connections is up to the caller (<c>HubConnectionRegistry</c>),
/// which knows whether that is now or after a notice had time to arrive.
/// </summary>
internal static class SessionRevocation
{
    /// <summary>
    /// Ends every active session of <paramref name="userId"/> except
    /// <paramref name="keepSessionId"/>, and stamps the account
    /// (<see cref="User.SessionsRevokedAt"/>) so that what was authorized
    /// before and finishes later does not count any more.
    /// </summary>
    public static async Task RevokeAllAsync(
        InfernoDbContext db,
        Guid userId,
        DateTimeOffset now,
        string reason,
        CancellationToken cancellationToken,
        Guid? keepSessionId = null)
    {
        var sessions = db.UserSessions.Where(session => session.UserId == userId && session.RevokedAt == null);
        var tokens = db.RefreshTokens.Where(token => token.UserId == userId && token.RevokedAt == null);
        if (keepSessionId is { } keep)
        {
            sessions = sessions.Where(session => session.Id != keep);
            tokens = tokens.Where(token => token.SessionId != keep);
        }

        await sessions.ExecuteUpdateAsync(setters => setters
            .SetProperty(session => session.RevokedAt, now)
            .SetProperty(session => session.RevokedReason, reason), cancellationToken);
        await RevokeTokensAsync(tokens, now, reason, cancellationToken);
        await db.Users
            .Where(user => user.Id == userId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.SessionsRevokedAt, now), cancellationToken);
    }

    /// <summary>Ends the named sessions of <paramref name="userId"/> that are still active.</summary>
    public static async Task RevokeAsync(
        InfernoDbContext db,
        Guid userId,
        IReadOnlyCollection<Guid> sessionIds,
        DateTimeOffset now,
        string reason,
        CancellationToken cancellationToken)
    {
        if (sessionIds.Count == 0)
        {
            return;
        }

        await db.UserSessions
            .Where(session => session.UserId == userId && session.RevokedAt == null && sessionIds.Contains(session.Id))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(session => session.RevokedAt, now)
                .SetProperty(session => session.RevokedReason, reason), cancellationToken);
        await RevokeTokensAsync(
            db.RefreshTokens.Where(token => token.UserId == userId && token.RevokedAt == null && sessionIds.Contains(token.SessionId)),
            now,
            reason,
            cancellationToken);
    }

    /// <summary>
    /// Not as "rotated": only a rotated token presented again counts as
    /// theft. A signed-out device that tries its token once more must not
    /// end the sessions that were kept.
    /// </summary>
    public static Task RevokeTokensAsync(
        IQueryable<RefreshToken> tokens,
        DateTimeOffset now,
        string reason,
        CancellationToken cancellationToken) =>
        tokens.ExecuteUpdateAsync(setters => setters
            .SetProperty(token => token.RevokedAt, now)
            .SetProperty(token => token.RevokedReason, reason), cancellationToken);
}

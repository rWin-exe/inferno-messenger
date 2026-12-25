using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Util;
using Inferno.Shared.Validation;

namespace Inferno.Server.Auth;

public sealed class AuthService(
    IDbContextFactory<InfernoDbContext> dbFactory,
    IPasswordHasher passwordHasher,
    TwoFactorService twoFactor,
    JwtTokenService jwtTokens,
    InfernoOptions options,
    TimeProvider timeProvider,
    RegistrationGate registrationGate,
    SetupCode setupCode,
    LoginThrottle loginThrottle,
    HubConnectionRegistry connections,
    ILogger<AuthService> logger)
{
    internal const int MaxAcceptedPasswordLength = 1024;

    /// <summary>The longest user name the schema stores (see <c>InfernoDbContext</c>).</summary>
    internal const int MaxStoredUsernameLength = 24;

    /// <summary>
    /// How long a client that lost the answer to its refresh may present the
    /// token again (see <see cref="TryReissueAfterLostResponseAsync"/>).
    /// </summary>
    internal static readonly TimeSpan LostResponseGrace = TimeSpan.FromSeconds(30);

    private const string RotatedReason = "rotated";
    private const string SupersededReason = "superseded";

    /// <param name="clientName">The program that registers (<see cref="ClientNames"/>); the first session is named after it.</param>
    public async Task<AuthResponse> RegisterAsync(
        RegisterRequest request,
        string clientName,
        CancellationToken cancellationToken)
    {
        var username = AuthRules.NormalizeUsername(request.Username);
        var displayName = ChatText.NormalizeSingleLine(request.DisplayName);
        var inviteCode = AuthRules.NormalizeInviteCode(request.InviteCode);
        var limits = options.Limits;

        if (!CredentialRules.IsValidUsername(username, limits))
        {
            throw new AuthException(
                "invalid_username",
                $"The username must be {limits.UsernameMinLength}-{limits.UsernameMaxLength} characters and contain only letters, numbers, '_' or '-'.");
        }

        if (!ChatText.IsValidDisplayName(displayName, limits))
        {
            throw new AuthException(
                "invalid_display_name",
                $"The display name must be {limits.DisplayNameMinLength}-{limits.DisplayNameMaxLength} characters.");
        }

        if (!CredentialRules.IsValidPassword(request.Password, limits))
        {
            throw new AuthException(
                "invalid_password",
                $"The password must be at least {limits.PasswordMinLength} characters.");
        }

        // Reject requests that cannot succeed before paying for Argon2 (64 MiB
        // and several iterations per hash): without this, anyone could make
        // the server hash passwords for registrations it would refuse anyway.
        await using (var precheck = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            await EnsureRegistrationAllowedAsync(precheck, username, inviteCode, cancellationToken);
        }

        var passwordHash = await passwordHasher.HashAsync(request.Password, cancellationToken);

        await registrationGate.Semaphore.WaitAsync(cancellationToken);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

            // Authoritative checks, serialized by the gate: the state may have
            // changed while the password was being hashed.
            var (hasUsers, invite) = await EnsureRegistrationAllowedAsync(db, username, inviteCode, cancellationToken);
            var role = hasUsers ? InfernoRoles.Member : InfernoRoles.Admin;
            if (invite is not null)
            {
                invite.Uses++;
            }

            var now = timeProvider.GetUtcNow();
            var user = new User
            {
                Id = Guid.NewGuid(),
                Username = username,
                DisplayName = displayName,
                PasswordHash = passwordHash,
                Role = role,
                Accent = AccentPalette.ForId(Guid.NewGuid()),
                Status = string.Empty,
                CreatedAt = now,
                LastSeenAt = now
            };

            db.Users.Add(user);
            var session = StartSession(db, user.Id, clientName, now);
            var refresh = IssueRefreshToken(db, session, now);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            if (!hasUsers)
            {
                setupCode.Consume();
            }

            logger.LogInformation("Registered user {Username} with role {Role}.", username, role);
            return Respond(user, session, refresh);
        }
        finally
        {
            registrationGate.Semaphore.Release();
        }
    }

    /// <summary>
    /// Throws when a registration with this name and invite cannot succeed.
    /// Returns whether accounts exist (the first one becomes administrator)
    /// and the tracked invite to count the registration against, if one is
    /// required.
    /// </summary>
    private async Task<(bool HasUsers, Invite? Invite)> EnsureRegistrationAllowedAsync(
        InfernoDbContext db,
        string username,
        string inviteCode,
        CancellationToken cancellationToken)
    {
        var hasUsers = await db.Users.AnyAsync(cancellationToken);
        Invite? invite = null;
        if (!hasUsers)
        {
            // The first account becomes the administrator: only with the
            // code the server wrote to its log, open registration or not.
            setupCode.EnsureLogged();
            if (!setupCode.Matches(inviteCode))
            {
                throw new AuthException(
                    "setup_code_invalid",
                    "The first account needs the setup code from the server log.",
                    StatusCodes.Status403Forbidden);
            }
        }
        else if (!options.Registration.Open)
        {
            if (string.IsNullOrWhiteSpace(inviteCode))
            {
                throw new AuthException("invite_required", "This server requires an invite code.", StatusCodes.Status403Forbidden);
            }

            var inviteHash = SecureTokens.Hash(inviteCode);
            var now = timeProvider.GetUtcNow();
            invite = await db.Invites.FirstOrDefaultAsync(x => x.CodeHash == inviteHash, cancellationToken);
            if (invite is null || invite.RevokedAt is not null || invite.ExpiresAt <= now || invite.Uses >= invite.MaxUses)
            {
                throw new AuthException("invite_invalid", "This invite code is invalid or has expired.", StatusCodes.Status403Forbidden);
            }
        }

        if (await db.Users.AnyAsync(x => x.Username == username, cancellationToken))
        {
            throw new AuthException("username_taken", "This username is already taken.", StatusCodes.Status409Conflict);
        }

        return (hasUsers, invite);
    }

    /// <param name="network">
    /// The caller's rate-limit partition (address, or /64 for IPv6); see
    /// <see cref="LoginThrottle"/>.
    /// </param>
    /// <param name="clientName">The program that signs in (<see cref="ClientNames"/>); the new session is named after it.</param>
    public async Task<AuthResponse> LoginAsync(
        LoginRequest request,
        string network,
        string clientName,
        CancellationToken cancellationToken)
    {
        var username = AuthRules.NormalizeUsername(request.Username);
        var password = request.Password ?? string.Empty;

        // No account can have a longer name or password (the configurable
        // maximums are clamped to these), so reject them before anything is
        // remembered or hashed. The per-account throttle below keeps the
        // names it sees: megabyte-sized ones filled the memory from a
        // single address within the rate limit.
        if (username.Length is 0 or > MaxStoredUsernameLength ||
            password.Length > MaxAcceptedPasswordLength)
        {
            throw new AuthException("invalid_credentials", "Invalid username or password.", StatusCodes.Status401Unauthorized);
        }

        if (!loginThrottle.TryBegin(username, network))
        {
            throw new AuthException(
                "login_throttled",
                "Too many failed sign-ins to this account. Try again later or sign in with a passkey.",
                StatusCodes.Status429TooManyRequests);
        }

        bool? passwordCorrect = null;
        try
        {
            var response = await CheckPasswordAndSignInAsync(
                username,
                password,
                request.TotpCode,
                clientName,
                wrongPassword: () => passwordCorrect = false,
                cancellationToken);
            passwordCorrect = true;
            return response;
        }
        finally
        {
            loginThrottle.End(username, network, passwordCorrect);
        }
    }

    private async Task<AuthResponse> CheckPasswordAndSignInAsync(
        string username,
        string password,
        string? totpCode,
        string clientName,
        Action wrongPassword,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var user = await db.Users.FirstOrDefaultAsync(x => x.Username == username, cancellationToken);

        if (user is null)
        {
            await passwordHasher.VerifyAsync(password, passwordHasher.DummyHash, cancellationToken);
            wrongPassword();
            throw new AuthException("invalid_credentials", "Invalid username or password.", StatusCodes.Status401Unauthorized);
        }

        var verifiedHash = user.PasswordHash;
        var sessionsRevokedAt = user.SessionsRevokedAt;
        var verification = await passwordHasher.VerifyAsync(password, verifiedHash, cancellationToken);
        if (verification == PasswordVerificationResult.Failed)
        {
            wrongPassword();
            throw new AuthException("invalid_credentials", "Invalid username or password.", StatusCodes.Status401Unauthorized);
        }

        if (user.BannedAt is not null)
        {
            throw new AuthException("account_banned", "This account has been banned.", StatusCodes.Status403Forbidden);
        }

        if (user.TotpEnabledAt is not null)
        {
            if (string.IsNullOrWhiteSpace(totpCode))
            {
                throw new AuthException("totp_required", "Two-factor authentication code required.", StatusCodes.Status401Unauthorized);
            }

            if (!await twoFactor.VerifyLoginAsync(user, totpCode, cancellationToken))
            {
                throw new AuthException("totp_invalid", "Invalid authentication code.", StatusCodes.Status401Unauthorized);
            }
        }

        var rehashed = verification == PasswordVerificationResult.SuccessRehashNeeded
            ? await passwordHasher.HashAsync(password, cancellationToken)
            : null;

        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // The password was checked against the hash loaded above, and the
        // check took a while. A password change, a reset or "sign out other
        // devices" that was committed meanwhile ended the sessions that
        // existed then; a session started now for the old password would
        // have outlived it.
        var stillCurrent = await db.Users
            .Where(x => x.Id == user.Id &&
                        x.PasswordHash == verifiedHash &&
                        x.SessionsRevokedAt == sessionsRevokedAt)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSeenAt, now), cancellationToken);
        if (stillCurrent == 0)
        {
            throw new AuthException("invalid_credentials", "Invalid username or password.", StatusCodes.Status401Unauthorized);
        }

        user.LastSeenAt = now;
        if (rehashed is not null)
        {
            user.PasswordHash = rehashed;
        }

        var expiredTokens = await db.RefreshTokens
            .Where(x => x.UserId == user.Id && x.ExpiresAt < now.AddDays(-1))
            .ToListAsync(cancellationToken);
        if (expiredTokens.Count > 0)
        {
            db.RefreshTokens.RemoveRange(expiredTokens);
        }

        var session = StartSession(db, user.Id, clientName, now);
        var refresh = IssueRefreshToken(db, session, now);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Respond(user, session, refresh);
    }

    /// <summary>A new session for an account whose sign-in was verified elsewhere (a passkey).</summary>
    public async Task<AuthResponse> IssueSessionAsync(Guid userId, string clientName, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var user = await db.Users.FirstOrDefaultAsync(x => x.Id == userId, cancellationToken)
                   ?? throw new AuthException("unauthorized", "Unknown user.", StatusCodes.Status401Unauthorized);
        if (user.BannedAt is not null)
        {
            throw new AuthException("account_banned", "This account has been banned.", StatusCodes.Status403Forbidden);
        }

        var now = timeProvider.GetUtcNow();
        user.LastSeenAt = now;
        var session = StartSession(db, user.Id, clientName, now);
        var refresh = IssueRefreshToken(db, session, now);
        await db.SaveChangesAsync(cancellationToken);
        return Respond(user, session, refresh);
    }

    public async Task<AuthResponse> RefreshAsync(RefreshRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
        {
            throw new AuthException("invalid_refresh_token", "Invalid refresh token.", StatusCodes.Status401Unauthorized);
        }

        if (HashAttemptId(request.AttemptId) is null)
        {
            throw new AuthException("refresh_attempt_invalid", "Every refresh names its attempt.", StatusCodes.Status400BadRequest);
        }

        var hash = SecureTokens.Hash(request.RefreshToken);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var token = await db.RefreshTokens
            .Include(x => x.User)
            .Include(x => x.Session)
            .FirstOrDefaultAsync(x => x.TokenHash == hash, cancellationToken);

        if (token is null)
        {
            throw new AuthException("invalid_refresh_token", "Invalid refresh token.", StatusCodes.Status401Unauthorized);
        }

        var now = timeProvider.GetUtcNow();

        if (token.RevokedAt is not null)
        {
            // Only a token that was already rotated signals theft (two parties
            // hold the same rotation chain), and only while its session is
            // active. A token revoked by logout, ban, password change or
            // removal is simply invalid; treating it as reuse would let the
            // signed-out device end the sessions the user just kept.
            if (token.RevokedReason == RotatedReason && token.Session.RevokedAt is null)
            {
                if (await TryReissueAfterLostResponseAsync(db, token, request.AttemptId, now, cancellationToken) is { } reissued)
                {
                    return reissued;
                }

                logger.LogWarning("Refresh token reuse detected for user {UserId}; revoking all sessions.", token.UserId);
                db.ChangeTracker.Clear();
                await RevokeAfterTheftAsync(db, token.UserId, now, cancellationToken);
            }

            throw new AuthException("invalid_refresh_token", "Invalid refresh token.", StatusCodes.Status401Unauthorized);
        }

        if (token.User.BannedAt is not null)
        {
            await SessionRevocation.RevokeAllAsync(db, token.UserId, now, "banned", cancellationToken);
            throw new AuthException("account_banned", "This account has been banned.", StatusCodes.Status403Forbidden);
        }

        if (token.ExpiresAt <= now || token.Session.RevokedAt is not null)
        {
            // The session cannot be renewed any more: it leaves the device
            // list now rather than with the next cleanup.
            token.RevokedAt = now;
            token.RevokedReason = "expired";
            token.Session.RevokedAt ??= now;
            token.Session.RevokedReason ??= "expired";
            await db.SaveChangesAsync(cancellationToken);
            throw new AuthException("invalid_refresh_token", "Invalid refresh token.", StatusCodes.Status401Unauthorized);
        }

        token.RevokedAt = now;
        token.RevokedReason = RotatedReason;

        var refresh = IssueRefreshToken(db, token.Session, now);
        token.ReplacedById = refresh.Entity.Id;
        token.RotationAttemptHash = HashAttemptId(request.AttemptId);
        token.User.LastSeenAt = now;

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another request changed this refresh token first. If that was
            // a rotation, two parties hold the same token: revoke every
            // session so a leaked/replayed token cannot create a second one.
            // A logout, password change or removal that landed in between
            // only makes this token invalid; treating it as theft revoked
            // the session the user had just kept.
            db.ChangeTracker.Clear();
            var revokedBecause = await db.RefreshTokens.AsNoTracking()
                .Where(item => item.Id == token.Id)
                .Select(item => item.RevokedReason)
                .FirstOrDefaultAsync(cancellationToken);
            if (revokedBecause == RotatedReason)
            {
                await RevokeAfterTheftAsync(db, token.UserId, now, cancellationToken);
            }

            throw new AuthException(
                "invalid_refresh_token",
                "Invalid refresh token.",
                StatusCodes.Status401Unauthorized);
        }

        return Respond(token.User, token.Session, refresh);
    }

    /// <summary>
    /// A client presents the token it rotated moments ago because the answer
    /// to that refresh never arrived (timeout, network switch). Treating that
    /// as theft signed the user out on every device. The repeat is honoured
    /// only when it carries the attempt ID of the original rotation (known to
    /// the client that sent it, not to someone who copied the token), comes
    /// within <see cref="LostResponseGrace"/>, and the successor has not been
    /// used. The unused successor is then retired and a new one issued, so
    /// the chain still has exactly one live token. Everything else stays
    /// theft.
    /// </summary>
    private async Task<AuthResponse?> TryReissueAfterLostResponseAsync(
        InfernoDbContext db,
        RefreshToken token,
        string? attemptId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (token.RevokedAt is not { } rotatedAt ||
            now - rotatedAt > LostResponseGrace ||
            token.ReplacedById is not { } successorId ||
            token.RotationAttemptHash is not { } expectedHash ||
            HashAttemptId(attemptId) is not { } presentedHash ||
            !CryptographicOperations.FixedTimeEquals(expectedHash, presentedHash) ||
            token.User.BannedAt is not null ||
            token.ExpiresAt <= now)
        {
            return null;
        }

        var successor = await db.RefreshTokens.FirstOrDefaultAsync(
            item => item.Id == successorId && item.RevokedAt == null,
            cancellationToken);
        if (successor is null)
        {
            return null;
        }

        successor.RevokedAt = now;
        successor.RevokedReason = SupersededReason;
        var refresh = IssueRefreshToken(db, token.Session, now);
        token.ReplacedById = refresh.Entity.Id;
        token.User.LastSeenAt = now;
        try
        {
            // RevokedAt is the concurrency token: if the successor was used
            // in the meantime, this fails and the reuse is handled as theft.
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return null;
        }

        logger.LogInformation(
            "Refresh token of {UserId} presented again within the grace period; reissued after a lost response.",
            token.UserId);
        return Respond(token.User, token.Session, refresh);
    }

    /// <summary>
    /// Ends the session of the refresh token, with its access tokens and
    /// realtime connections. Only the current token of a session does: a
    /// rotated one, which a thief could hold, signs nobody out.
    /// </summary>
    public async Task LogoutAsync(LogoutRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
        {
            return;
        }

        var hash = SecureTokens.Hash(request.RefreshToken);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var token = await db.RefreshTokens.AsNoTracking()
            .Where(x => x.TokenHash == hash && x.RevokedAt == null)
            .Select(x => new { x.UserId, x.SessionId })
            .FirstOrDefaultAsync(cancellationToken);
        if (token is null)
        {
            return;
        }

        await SessionRevocation.RevokeAsync(db, token.UserId, [token.SessionId], timeProvider.GetUtcNow(), "logout", cancellationToken);
        connections.AbortSession(token.SessionId);
    }

    /// <summary>
    /// Changes the password and ends every other session of the account.
    /// The caller's session goes on with fresh tokens.
    /// </summary>
    public async Task<AuthResponse> ChangePasswordAsync(
        Guid userId,
        Guid sessionId,
        ChangePasswordRequest request,
        CancellationToken cancellationToken)
    {
        if (!CredentialRules.IsValidPassword(request.NewPassword, options.Limits))
        {
            throw new AuthException(
                "invalid_password",
                $"The password must be at least {options.Limits.PasswordMinLength} characters.");
        }

        // "Changing" a temporary password to itself would only clear the
        // obligation to choose an own one.
        if (string.Equals(request.NewPassword, request.CurrentPassword, StringComparison.Ordinal))
        {
            throw new AuthException("password_unchanged", "Choose a password that differs from the current one.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var user = await LoadWithPasswordAsync(db, userId, request.CurrentPassword, cancellationToken);
        user.PasswordHash = await passwordHasher.HashAsync(request.NewPassword, cancellationToken);
        user.MustChangePassword = false;
        return await KeepOnlySessionAsync(db, user, sessionId, "password_changed", cancellationToken);
    }

    /// <summary>
    /// Ends every session of the account except the caller's, which goes on
    /// with fresh tokens. Requires the password so that a stolen session
    /// cannot keep locking the owner out.
    /// </summary>
    public async Task<AuthResponse> SignOutOtherSessionsAsync(
        Guid userId,
        Guid sessionId,
        SignOutOtherSessionsRequest request,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var user = await LoadWithPasswordAsync(db, userId, request.CurrentPassword, cancellationToken);
        return await KeepOnlySessionAsync(db, user, sessionId, "signed_out_others", cancellationToken);
    }

    /// <summary>
    /// Re-checks the password of a signed-in account before an action a
    /// session alone must not be able to take. Throws
    /// <c>current_password_invalid</c> (400) when it is wrong.
    /// </summary>
    public async Task VerifyCurrentPasswordAsync(
        Guid userId,
        string? password,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await LoadWithPasswordAsync(db, userId, password, cancellationToken);
    }

    /// <summary>
    /// Re-checks the password and, when the account has two-factor
    /// authentication, a current code from the authenticator or a recovery
    /// code, with the same lockout and replay protection as a sign-in. For
    /// what a session and a password alone must not be able to do. Throws
    /// <c>current_password_invalid</c>, <c>totp_required</c> or
    /// <c>totp_invalid</c>, all 400: the session itself stays valid.
    /// </summary>
    public async Task VerifyCurrentPasswordAndSecondFactorAsync(
        Guid userId,
        string? password,
        string? twoFactorCode,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var user = await LoadWithPasswordAsync(db, userId, password, cancellationToken);
        if (user.TotpEnabledAt is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(twoFactorCode))
        {
            throw new AuthException("totp_required", "Two-factor authentication code required.");
        }

        if (!await twoFactor.VerifyLoginAsync(user, twoFactorCode.Trim(), cancellationToken))
        {
            throw new AuthException("totp_invalid", "Invalid authentication code.");
        }
    }

    private async Task<User> LoadWithPasswordAsync(
        InfernoDbContext db,
        Guid userId,
        string? password,
        CancellationToken cancellationToken)
    {
        var user = await db.Users.FirstOrDefaultAsync(x => x.Id == userId, cancellationToken)
                   ?? throw new AuthException("unauthorized", "Unknown user.", StatusCodes.Status401Unauthorized);
        if (user.BannedAt is not null)
        {
            throw new AuthException("account_banned", "This account has been banned.", StatusCodes.Status403Forbidden);
        }

        // 400 rather than 401: a wrong password here must not make the client
        // treat its (valid) session as expired.
        if (string.IsNullOrEmpty(password) ||
            password.Length > MaxAcceptedPasswordLength ||
            await passwordHasher.VerifyAsync(password, user.PasswordHash, cancellationToken) == PasswordVerificationResult.Failed)
        {
            throw new AuthException("current_password_invalid", "The current password is not correct.");
        }

        return user;
    }

    /// <summary>
    /// Replaces a user's password with a random temporary one (administrator
    /// reset or the <c>--reset-password</c> command) and ends all of the
    /// user's sessions. The user is asked to choose a new password after
    /// signing in.
    /// </summary>
    public async Task<string> ResetPasswordAsync(
        Guid userId,
        bool resetTwoFactor,
        CancellationToken cancellationToken)
    {
        var temporary = TemporaryPassword.Create(options.Limits.PasswordMinLength);
        var temporaryHash = await passwordHasher.HashAsync(temporary, cancellationToken);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // The deletes and revocations below run as their own statements; one
        // transaction keeps a failure from leaving e.g. 2FA half removed.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var user = await db.Users.FirstOrDefaultAsync(x => x.Id == userId, cancellationToken)
                   ?? throw new ChatException("user_not_found", "User not found.");

        user.PasswordHash = temporaryHash;
        user.MustChangePassword = true;

        // A passkey signs in without password or second factor. One that
        // somebody else added to the account would have survived the reset
        // that was meant to lock them out.
        var removedPasskeys = await db.Passkeys
            .Where(passkey => passkey.UserId == userId)
            .ExecuteDeleteAsync(cancellationToken);
        if (resetTwoFactor)
        {
            user.TotpSecret = null;
            user.TotpEnabledAt = null;
            user.TotpLastUsedStep = null;
            await db.RecoveryCodes.Where(code => code.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        }

        await SessionRevocation.RevokeAllAsync(db, user.Id, timeProvider.GetUtcNow(), "password_reset", cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        logger.LogWarning(
            "Password of {UserId} was reset{TwoFactor}; all sessions were revoked and {Passkeys} passkey(s) removed.",
            userId,
            resetTwoFactor ? " together with two-factor authentication" : string.Empty,
            removedPasskeys);
        return temporary;
    }

    /// <summary>
    /// Ends every session of the account but <paramref name="sessionId"/>
    /// (the caller's), and gives that one fresh tokens: its old refresh
    /// token is revoked with the others, so whoever copied it is out too.
    /// Its realtime connections stay, every other one is closed.
    /// </summary>
    private async Task<AuthResponse> KeepOnlySessionAsync(
        InfernoDbContext db,
        User user,
        Guid sessionId,
        string reason,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        user.LastSeenAt = now;

        // Ending the other sessions and saving the new password and tokens
        // succeed or fail together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var session = await db.UserSessions.FirstOrDefaultAsync(
                          item => item.Id == sessionId && item.UserId == user.Id && item.RevokedAt == null,
                          cancellationToken)
                      ?? throw new AuthException("unauthorized", "This session has ended.", StatusCodes.Status401Unauthorized);
        await SessionRevocation.RevokeAllAsync(db, user.Id, now, reason, cancellationToken, keepSessionId: sessionId);
        await SessionRevocation.RevokeTokensAsync(
            db.RefreshTokens.Where(token => token.SessionId == sessionId && token.RevokedAt == null),
            now,
            reason,
            cancellationToken);
        var refresh = IssueRefreshToken(db, session, now);

        // Earlier access tokens of this session go too: whoever copied one
        // is out at once, not when it expires. The new one starts at the
        // cut-off.
        session.TokensNotBefore = EndOfSecond(now);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var closed = connections.AbortUser(user.Id, exceptSessionId: sessionId);
        logger.LogInformation(
            "All other sessions of {UserId} were ended ({Reason}); {Connections} realtime connections closed.",
            user.Id,
            reason,
            closed);
        return Respond(user, session, refresh);
    }

    /// <summary>
    /// The end of the current second: JWT "nbf" has whole seconds, so a cut-off
    /// rounded down would spare a token issued earlier in the same second.
    /// </summary>
    private static DateTimeOffset EndOfSecond(DateTimeOffset now) =>
        new(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerSecond + TimeSpan.TicksPerSecond, TimeSpan.Zero);

    /// <summary>
    /// True when an access token that became valid at <paramref name="notBefore"/>
    /// was issued before its session's cut-off (<see cref="UserSession.TokensNotBefore"/>).
    /// </summary>
    public static bool IsBeforeCutOff(DateTimeOffset? tokensNotBefore, DateTime notBefore) =>
        tokensNotBefore is { } cutOff &&
        DateTime.SpecifyKind(notBefore, DateTimeKind.Utc) < cutOff.UtcDateTime;

    /// <summary>SHA-256 of a plausible attempt ID (16-128 characters), else null.</summary>
    private static byte[]? HashAttemptId(string? attemptId) =>
        attemptId is { Length: >= 16 and <= 128 }
            ? SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(attemptId))
            : null;

    private static UserSession StartSession(InfernoDbContext db, Guid userId, string clientName, DateTimeOffset now)
    {
        var session = new UserSession
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            ClientName = clientName,
            CreatedAt = now,
            LastSeenAt = now
        };
        db.UserSessions.Add(session);
        return session;
    }

    /// <summary>A new refresh token of <paramref name="session"/>, which counts as seen now.</summary>
    private (string Token, RefreshToken Entity) IssueRefreshToken(InfernoDbContext db, UserSession session, DateTimeOffset now)
    {
        var refreshToken = SecureTokens.CreateRefreshToken();
        var days = Math.Clamp(options.Auth.RefreshTokenDays, 1, 90);
        var entity = new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = session.UserId,
            SessionId = session.Id,
            TokenHash = SecureTokens.Hash(refreshToken),
            CreatedAt = now,
            ExpiresAt = now.AddDays(days)
        };
        session.LastSeenAt = now;
        db.RefreshTokens.Add(entity);
        return (refreshToken, entity);
    }

    private AuthResponse Respond(User user, UserSession session, (string Token, RefreshToken Entity) refresh)
    {
        var sessionId = session.Id;
        var access = jwtTokens.CreateAccessToken(user, sessionId, session.TokensNotBefore);
        return new AuthResponse(
            access.Token,
            access.ExpiresAt,
            refresh.Token,
            refresh.Entity.ExpiresAt,
            DtoMapper.ToUserDto(user),
            sessionId);
    }

    /// <summary>
    /// A refresh token was used twice: someone else holds the rotation chain.
    /// Revoking the refresh tokens alone left the thief's access token valid
    /// for its lifetime and its realtime connection open for good, still
    /// receiving every room, whisper and presence event. Every session of
    /// the account ends (their access tokens with them), and every open
    /// connection of the account is closed.
    /// </summary>
    private async Task RevokeAfterTheftAsync(
        InfernoDbContext db,
        Guid userId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await SessionRevocation.RevokeAllAsync(db, userId, now, "token_reuse", cancellationToken);
        var aborted = connections.AbortUser(userId);
        logger.LogWarning(
            "Ended all sessions of {UserId} after refresh token reuse and closed {Connections} realtime connections.",
            userId,
            aborted);
    }
}

public sealed class RegistrationGate
{
    public SemaphoreSlim Semaphore { get; } = new(1, 1);
}

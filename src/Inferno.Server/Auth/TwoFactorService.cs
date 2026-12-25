using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using OtpNet;
using Inferno.Server.Data;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Auth;

public sealed class TwoFactorService(
    IDbContextFactory<InfernoDbContext> dbFactory,
    IDataProtectionProvider dataProtection,
    IPasswordHasher passwordHasher,
    RecoveryCodeHasher recoveryCodeHasher,
    TimeProvider timeProvider,
    ILogger<TwoFactorService>? logger = null)
{
    private const string AuthenticatorUnavailable =
        "The authenticator cannot be verified on this server. Use a recovery code, or ask an administrator to reset two-factor authentication.";

    private readonly IDataProtector _protector = dataProtection.CreateProtector("Inferno.TwoFactor.v1");

    /// <summary>
    /// Failed codes per account (login and disabling two-factor
    /// authentication) before codes are refused for a while.
    /// </summary>
    internal const int MaxFailedLoginCodes = 10;

    /// <summary>How long codes are refused after too many failures.</summary>
    internal static readonly TimeSpan FailedLoginLockout = TimeSpan.FromMinutes(15);

    // The auth rate limit is per IP; a caller who has the password could still
    // spread guesses for the 6-digit code over many addresses. Count failures
    // per account as well (single-node, see ADR-001).
    private readonly ConcurrentDictionary<Guid, FailedCodes> _failedLoginCodes = new();

    /// <summary>How long a started setup can be confirmed with a code.</summary>
    internal static readonly TimeSpan PendingSetupLifetime = TimeSpan.FromMinutes(15);

    // When each account's unconfirmed setup was started (in memory, like the
    // failure counts: after a restart the setup is simply started again).
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _pendingSetups = new();

    public async Task<TwoFactorSetupDto> SetupAsync(
        Guid userId,
        string? password,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var user = await db.Users.FirstOrDefaultAsync(item => item.Id == userId, cancellationToken)
                   ?? throw new AuthException("unauthorized", "Unknown user.", 401);

        await VerifyCurrentPasswordAsync(user, password, cancellationToken);
        PasskeyService.RequireOwnPassword(user);

        if (user.TotpEnabledAt is not null)
        {
            throw new AuthException("two_factor_already_enabled", "Two-factor authentication is already enabled.");
        }

        var secret = Base32Encoding.ToString(RandomNumberGenerator.GetBytes(20));
        user.TotpSecret = _protector.Protect(secret);
        user.TotpLastUsedStep = null;
        await db.SaveChangesAsync(cancellationToken);
        _pendingSetups[userId] = timeProvider.GetUtcNow();

        var label = Uri.EscapeDataString($"Inferno:{user.Username}");
        var issuer = Uri.EscapeDataString("Inferno");
        var uri = $"otpauth://totp/{label}?secret={secret}&issuer={issuer}&algorithm=SHA1&digits=6&period=30";

        return new TwoFactorSetupDto(secret, uri);
    }

    public async Task<IReadOnlyList<string>> EnableAsync(
        Guid userId,
        string? code,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var user = await db.Users.FirstOrDefaultAsync(item => item.Id == userId, cancellationToken)
                   ?? throw new AuthException("unauthorized", "Unknown user.", 401);

        if (user.TotpEnabledAt is not null)
        {
            throw new AuthException("two_factor_already_enabled", "Two-factor authentication is already enabled.");
        }

        // A setup that was started and never confirmed must not wait for a
        // code forever: whoever holds a session of the account (no password
        // needed here) could otherwise keep guessing until one fits, switch
        // two-factor authentication on with a secret the owner no longer
        // has, and receive the recovery codes. Setups are confirmed within
        // minutes, and guesses count against the same per-account lockout
        // as the sign-in.
        if (string.IsNullOrWhiteSpace(user.TotpSecret) ||
            !_pendingSetups.TryGetValue(userId, out var startedAt) ||
            timeProvider.GetUtcNow() - startedAt > PendingSetupLifetime)
        {
            throw new AuthException("two_factor_not_setup", "Start two-factor setup first.");
        }

        ThrowIfLockedOut(userId);

        var secret = Unprotect(user.TotpSecret);
        if (!VerifyTotp(secret, code, out var step))
        {
            RecordFailedLoginCode(userId);
            throw new AuthException("totp_invalid", "Invalid authentication code.");
        }

        _pendingSetups.TryRemove(userId, out _);
        _failedLoginCodes.TryRemove(userId, out _);
        user.TotpEnabledAt = timeProvider.GetUtcNow();
        user.TotpLastUsedStep = step;

        var recoveryCodes = new List<string>();
        var existing = await db.RecoveryCodes.Where(item => item.UserId == userId).ToListAsync(cancellationToken);
        db.RecoveryCodes.RemoveRange(existing);

        for (var index = 0; index < 8; index++)
        {
            var raw = Base32Encoding.ToString(RandomNumberGenerator.GetBytes(5)).TrimEnd('=');
            var formatted = $"{raw[..4]}-{raw[4..]}";
            recoveryCodes.Add(formatted);
            db.RecoveryCodes.Add(new RecoveryCode
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                CodeHash = recoveryCodeHasher.Hash(formatted),
                CreatedAt = timeProvider.GetUtcNow()
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        return recoveryCodes;
    }

    public async Task DisableAsync(
        Guid userId,
        string? password,
        string? code,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var user = await db.Users.FirstOrDefaultAsync(item => item.Id == userId, cancellationToken)
                   ?? throw new AuthException("unauthorized", "Unknown user.", 401);

        await VerifyCurrentPasswordAsync(user, password, cancellationToken);

        if (user.TotpEnabledAt is null || string.IsNullOrWhiteSpace(user.TotpSecret))
        {
            throw new AuthException("two_factor_not_enabled", "Two-factor authentication is not enabled.");
        }

        // Same per-account limit as the login: with a stolen session and the
        // password, this endpoint would otherwise be an unlimited oracle for
        // the 6-digit code, and a hit removes the second factor altogether.
        ThrowIfLockedOut(user.Id);

        // A secret that can no longer be decrypted (lost key ring) must not
        // trap the account: a recovery code still turns two-factor
        // authentication off, after which it can be set up again.
        var secret = TryUnprotect(user);
        var step = -1L;
        var totpValid = secret is not null &&
                        VerifyTotp(secret, code, out step) &&
                        step > (user.TotpLastUsedStep ?? -1);
        var recoveryValid = !totpValid && await TryUseRecoveryCodeAsync(db, user.Id, code, cancellationToken);

        if (!totpValid && !recoveryValid)
        {
            RecordFailedLoginCode(user.Id);
            throw secret is null
                ? new AuthException("two_factor_unavailable", AuthenticatorUnavailable)
                : new AuthException("totp_invalid", "Invalid authentication code.");
        }

        _failedLoginCodes.TryRemove(user.Id, out _);

        user.TotpSecret = null;
        user.TotpEnabledAt = null;
        user.TotpLastUsedStep = null;
        var codes = await db.RecoveryCodes.Where(item => item.UserId == userId).ToListAsync(cancellationToken);
        db.RecoveryCodes.RemoveRange(codes);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Re-checks the password of a signed-in user. A wrong password answers
    /// 400, not 401: the session is valid, and a 401 made the client refresh
    /// its tokens and resend the same wrong password.
    /// </summary>
    private async Task VerifyCurrentPasswordAsync(User user, string? password, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(password) ||
            password.Length > AuthService.MaxAcceptedPasswordLength ||
            await passwordHasher.VerifyAsync(password, user.PasswordHash, cancellationToken) == PasswordVerificationResult.Failed)
        {
            throw new AuthException("current_password_invalid", "The current password is not correct.");
        }
    }

    public async Task<bool> VerifyLoginAsync(
        User user,
        string? code,
        CancellationToken cancellationToken)
    {
        if (user.TotpEnabledAt is null)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(user.TotpSecret))
        {
            return false;
        }

        ThrowIfLockedOut(user.Id);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var current = await db.Users.FirstOrDefaultAsync(item => item.Id == user.Id, cancellationToken);
        if (current is null || current.TotpEnabledAt is null || string.IsNullOrWhiteSpace(current.TotpSecret))
        {
            return false;
        }

        // Without a readable secret the authenticator code cannot be checked,
        // but recovery codes do not depend on it and must keep working.
        var secret = TryUnprotect(current);
        if (secret is not null &&
            VerifyTotp(secret, code, out var step) &&
            step > (current.TotpLastUsedStep ?? -1))
        {
            // Claim the time step with a single conditional UPDATE. A
            // read-modify-write let two concurrent logins with the same
            // observed code both pass the "newer than last used" check.
            var claimed = await db.Users
                .Where(item => item.Id == current.Id &&
                               (item.TotpLastUsedStep == null || item.TotpLastUsedStep < step))
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(item => item.TotpLastUsedStep, step),
                    cancellationToken);
            if (claimed == 1)
            {
                // The caller's entity is left alone: saved later with the
                // rest of a sign-in, an older value would overwrite a newer
                // step that another sign-in claimed in between, and that
                // step's code could be used once more.
                _failedLoginCodes.TryRemove(user.Id, out _);
                return true;
            }
        }

        var recoveryValid = await TryUseRecoveryCodeAsync(db, current.Id, code, cancellationToken);
        if (recoveryValid)
        {
            _failedLoginCodes.TryRemove(user.Id, out _);
        }
        else
        {
            RecordFailedLoginCode(user.Id);
            if (secret is null)
            {
                // "Wrong code" would send the user back to an authenticator
                // that cannot work here; name the way out instead.
                throw new AuthException("two_factor_unavailable", AuthenticatorUnavailable);
            }
        }

        return recoveryValid;
    }

    private void ThrowIfLockedOut(Guid userId)
    {
        if (_failedLoginCodes.TryGetValue(userId, out var failures) &&
            failures.LockedUntil is { } until &&
            until > timeProvider.GetUtcNow())
        {
            throw new AuthException(
                "totp_locked",
                "Too many invalid two-factor codes. Try again later.",
                StatusCodes.Status429TooManyRequests);
        }
    }

    private void RecordFailedLoginCode(Guid userId)
    {
        var now = timeProvider.GetUtcNow();
        _failedLoginCodes.AddOrUpdate(
            userId,
            _ => new FailedCodes(1, now, null),
            (_, previous) =>
            {
                // Count within a rolling lockout-sized window; start over
                // after a lockout has expired or the last failure is old.
                var stale = previous.LockedUntil is { } until
                    ? until <= now
                    : now - previous.LastFailure > FailedLoginLockout;
                var count = stale ? 1 : previous.Count + 1;
                return new FailedCodes(
                    count,
                    now,
                    count >= MaxFailedLoginCodes ? now + FailedLoginLockout : null);
            });
    }

    private sealed record FailedCodes(int Count, DateTimeOffset LastFailure, DateTimeOffset? LockedUntil);

    public async Task<bool> TryUseRecoveryCodeAsync(
        InfernoDbContext db,
        Guid userId,
        string? code,
        CancellationToken cancellationToken)
    {
        var normalized = RecoveryCodeHasher.Normalize(code);
        if (normalized is null)
        {
            return false;
        }

        var hash = recoveryCodeHasher.Hash(normalized);
        var recoveryId = await db.RecoveryCodes
            .Where(item => item.UserId == userId && item.UsedAt == null && item.CodeHash == hash)
            .Select(item => (Guid?)item.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (recoveryId is null)
        {
            return false;
        }

        // Consume atomically: only the request whose UPDATE flips UsedAt from
        // null wins, so one recovery code cannot be redeemed twice in parallel.
        var now = timeProvider.GetUtcNow();
        var claimed = await db.RecoveryCodes
            .Where(item => item.Id == recoveryId.Value && item.UsedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.UsedAt, now), cancellationToken);
        return claimed == 1;
    }

    private bool VerifyTotp(string secret, string? code, out long timeWindowUsed)
    {
        timeWindowUsed = -1;
        if (string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        try
        {
            var totp = new Totp(Base32Encoding.ToBytes(secret));
            return totp.VerifyTotp(
                timeProvider.GetUtcNow().UtcDateTime,
                code.Trim(),
                out timeWindowUsed,
                VerificationWindow.RfcSpecifiedNetworkDelay);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// The user's TOTP secret, or null when the stored value cannot be
    /// decrypted any more, e.g. because the key ring in <c>keys/</c> was lost
    /// or restored without the certificate that protects it.
    /// </summary>
    private string? TryUnprotect(User user)
    {
        try
        {
            return _protector.Unprotect(user.TotpSecret!);
        }
        catch (Exception exception)
        {
            logger?.LogError(
                exception,
                "The two-factor secret of {UserId} cannot be decrypted. Only recovery codes work for this account until two-factor authentication is reset.",
                user.Id);
            return null;
        }
    }

    private string Unprotect(string secret)
    {
        try
        {
            return _protector.Unprotect(secret);
        }
        catch (Exception)
        {
            throw new AuthException("two_factor_invalid_secret", "Two-factor setup is invalid; please set it up again.");
        }
    }
}

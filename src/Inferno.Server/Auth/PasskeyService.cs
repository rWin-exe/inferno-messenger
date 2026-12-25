using System.Text;
using System.Text.Json;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Microsoft.EntityFrameworkCore;
using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Validation;
using static Fido2NetLib.Objects.PublicKeyCredentialType;

namespace Inferno.Server.Auth;

public sealed class PasskeyService(
    IFido2 fido2,
    IDbContextFactory<InfernoDbContext> dbFactory,
    AuthService authService,
    IPasswordHasher passwordHasher,
    TwoFactorService twoFactor,
    PasskeyCeremonyStore ceremonies,
    SecurityNotifier security,
    TimeProvider timeProvider,
    ILogger<PasskeyService> logger)
{
    private static readonly JsonDocumentOptions JsonDocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    /// <param name="sessionId">The session that asks; the passkey is only stored while it is active.</param>
    public async Task<PasskeyCeremonyDto> BeginRegistrationAsync(
        Guid userId,
        Guid sessionId,
        PasskeyRegisterBeginRequest request,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var user = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == userId, cancellationToken)
            ?? throw new AuthException("unauthorized", "Unknown user.", StatusCodes.Status401Unauthorized);
        if (user.BannedAt is not null)
        {
            throw new AuthException("account_banned", "This account has been banned.", StatusCodes.Status403Forbidden);
        }

        RequireOwnPassword(user);
        await VerifyStepUpAsync(user, request, cancellationToken);
        var nickname = request.Nickname;

        var existing = await db.Passkeys.AsNoTracking()
            .Where(item => item.UserId == userId)
            .Select(item => item.CredentialId)
            .ToListAsync(cancellationToken);

        var options = fido2.RequestNewCredential(new RequestNewCredentialParams
        {
            User = new Fido2User
            {
                Id = user.Id.ToByteArray(),
                Name = user.Username,
                DisplayName = user.DisplayName
            },
            ExcludeCredentials = existing
                .Select(id => new PublicKeyCredentialDescriptor(PublicKey, id))
                .ToArray(),
            AuthenticatorSelection = new AuthenticatorSelection
            {
                ResidentKey = ResidentKeyRequirement.Preferred,
                UserVerification = UserVerificationRequirement.Required
            },
            AttestationPreference = AttestationConveyancePreference.None
        });

        var label = ChatText.NormalizeSingleLine(nickname);
        if (string.IsNullOrWhiteSpace(label))
        {
            label = "Passkey";
        }

        if (label.Length > 48)
        {
            label = label[..48];
        }

        var (ceremony, pollSecret) = ceremonies.Create(
            PasskeyCeremonyType.Register,
            userId,
            user.Username,
            options.ToJson(),
            label,
            CredentialStamp(user),
            sessionId);
        return new PasskeyCeremonyDto(ceremony.Id, pollSecret, $"/passkeys/ceremony/{ceremony.Id}");
    }

    /// <summary>
    /// Refused while the account still has a temporary password from an
    /// administrator reset. Whoever learned that password could otherwise add
    /// a passkey or a second factor of their own, and keep them after the
    /// owner chose a new password.
    /// </summary>
    internal static void RequireOwnPassword(User user)
    {
        if (user.MustChangePassword)
        {
            throw new AuthException(
                "password_change_required",
                "Choose your own password before adding a passkey or two-factor authentication.");
        }
    }

    /// <summary>
    /// Identifies the credentials a ceremony was authorized with: it changes
    /// with the password and whenever the account's sessions end together
    /// (password change or reset, "sign out other devices").
    /// </summary>
    private static byte[] CredentialStamp(User user) =>
        System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes($"{user.PasswordHash}|{user.SessionsRevokedAt?.UtcTicks}"));

    /// <summary>
    /// A passkey is a complete sign-in method that also replaces the second
    /// factor, so adding one needs the same proof as changing the password –
    /// plus the second factor when it is on. Otherwise a stolen access token
    /// (valid for minutes) could plant a passkey that keeps the attacker in
    /// the account after the owner changed the password and signed out
    /// everywhere. Failures answer 400, not 401: the session itself is valid.
    /// </summary>
    private async Task VerifyStepUpAsync(
        User user,
        PasskeyRegisterBeginRequest request,
        CancellationToken cancellationToken)
    {
        var password = request.CurrentPassword;
        if (string.IsNullOrEmpty(password) ||
            password.Length > AuthService.MaxAcceptedPasswordLength ||
            await passwordHasher.VerifyAsync(password, user.PasswordHash, cancellationToken) == PasswordVerificationResult.Failed)
        {
            throw new AuthException("current_password_invalid", "The current password is not correct.");
        }

        if (user.TotpEnabledAt is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(request.TotpCode))
        {
            throw new AuthException("totp_required", "Two-factor authentication code required.");
        }

        if (!await twoFactor.VerifyLoginAsync(user, request.TotpCode, cancellationToken))
        {
            throw new AuthException("totp_invalid", "Invalid authentication code.");
        }
    }

    public async Task<PasskeyCeremonyDto> BeginLoginAsync(
        string? username,
        CancellationToken cancellationToken)
    {
        var normalized = AuthRules.NormalizeUsername(username);
        if (string.IsNullOrWhiteSpace(normalized) || normalized.Length > AuthService.MaxStoredUsernameLength)
        {
            throw new AuthException("passkey_unavailable", "No passkey is registered for this account.", StatusCodes.Status401Unauthorized);
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var user = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Username == normalized, cancellationToken);
        if (user is null || user.BannedAt is not null)
        {
            throw new AuthException("passkey_unavailable", "No passkey is registered for this account.", StatusCodes.Status401Unauthorized);
        }

        var credentials = await db.Passkeys.AsNoTracking()
            .Where(item => item.UserId == user.Id)
            .ToListAsync(cancellationToken);
        if (credentials.Count == 0)
        {
            throw new AuthException("passkey_unavailable", "No passkey is registered for this account.", StatusCodes.Status401Unauthorized);
        }

        var options = fido2.GetAssertionOptions(new GetAssertionOptionsParams
        {
            AllowedCredentials = credentials
                .Select(item => new PublicKeyCredentialDescriptor(PublicKey, item.CredentialId, ParseTransports(item.Transports)))
                .ToArray(),
            UserVerification = UserVerificationRequirement.Required
        });

        var (ceremony, pollSecret) = ceremonies.Create(
            PasskeyCeremonyType.Login,
            user.Id,
            user.Username,
            options.ToJson());
        return new PasskeyCeremonyDto(ceremony.Id, pollSecret, $"/passkeys/ceremony/{ceremony.Id}");
    }

    public async Task<bool> CompleteRegistrationAsync(
        Guid ceremonyId,
        string? pollSecret,
        string responseJson,
        CancellationToken cancellationToken)
    {
        var ceremony = ceremonies.Get(ceremonyId);
        if (ceremony is null || ceremony.Type != PasskeyCeremonyType.Register ||
            !ceremonies.ValidatePollSecret(ceremony, pollSecret) ||
            !ceremony.TryBeginVerification())
        {
            throw new AuthException("passkey_ceremony_invalid", "This passkey ceremony is invalid or expired.", StatusCodes.Status400BadRequest);
        }

        try
        {
            var response = ParseAttestationResponse(responseJson);
            var options = CredentialCreateOptions.FromJson(ceremony.OptionsJson);
            var result = await fido2.MakeNewCredentialAsync(new MakeNewCredentialParams
            {
                AttestationResponse = response,
                OriginalOptions = options,
                IsCredentialIdUniqueToUserCallback = async (args, _) =>
                {
                    await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
                    return !await db.Passkeys.AnyAsync(
                        item => item.CredentialId == args.CredentialId,
                        cancellationToken);
                }
            }, cancellationToken);

            await using var saveDb = await dbFactory.CreateDbContextAsync(cancellationToken);

            // The password (and second factor) were proven when the ceremony
            // began. If the password was changed or reset, the sessions were
            // ended, the session that began it was removed or the account
            // was banned since, the proof belongs to someone who has been
            // locked out in the meantime.
            var owner = await saveDb.Users.AsNoTracking()
                .FirstOrDefaultAsync(item => item.Id == ceremony.UserId, cancellationToken);
            if (owner is null ||
                owner.BannedAt is not null ||
                owner.MustChangePassword ||
                ceremony.CredentialStamp is not { } stamp ||
                !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(stamp, CredentialStamp(owner)) ||
                ceremony.SessionId is not { } sessionId ||
                !await saveDb.UserSessions.AnyAsync(
                    item => item.Id == sessionId && item.UserId == owner.Id && item.RevokedAt == null,
                    cancellationToken))
            {
                logger.LogWarning(
                    "Passkey registration for user {UserId} refused: the account's credentials changed after the ceremony began.",
                    ceremony.UserId);
                ceremony.Fail("Der Passkey konnte nicht registriert werden.");
                return false;
            }

            var passkey = new PasskeyCredential
            {
                Id = Guid.NewGuid(),
                UserId = ceremony.UserId,
                CredentialId = result.Id,
                PublicKey = result.PublicKey,
                SignCount = result.SignCount,
                AaGuid = result.AaGuid,
                Transports = string.Join(',', result.Transports.Select(item => item.ToString())),
                Nickname = ceremony.Nickname ?? "Passkey",
                IsBackupEligible = result.IsBackupEligible,
                IsBackedUp = result.IsBackedUp,
                CreatedAt = timeProvider.GetUtcNow()
            };
            saveDb.Passkeys.Add(passkey);
            await saveDb.SaveChangesAsync(cancellationToken);

            ceremony.Complete("Passkey wurde registriert.", passkey: DtoMapper.ToPasskeySummaryDto(passkey));
            logger.LogInformation("Passkey registered for user {UserId}.", ceremony.UserId);
            await security.NotifyAsync(
                ceremony.UserId,
                SecurityNoticeKinds.PasskeyAdded,
                passkey.Nickname,
                passkey.Id,
                ceremony.SessionId);
            return true;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Passkey registration failed for user {UserId}.", ceremony.UserId);
            ceremony.Fail("Der Passkey konnte nicht registriert werden.");
            return false;
        }
    }

    /// <summary>
    /// Verifies the assertion from the browser. On success the session is not
    /// released yet: the browser shows the returned code, and
    /// <see cref="ClaimLoginAsync"/> hands the session to the app that types
    /// it. Null when the passkey could not be verified.
    /// </summary>
    public async Task<string?> CompleteLoginAsync(
        Guid ceremonyId,
        string? pollSecret,
        string responseJson,
        CancellationToken cancellationToken)
    {
        var ceremony = ceremonies.Get(ceremonyId);
        if (ceremony is null || ceremony.Type != PasskeyCeremonyType.Login ||
            !ceremonies.ValidatePollSecret(ceremony, pollSecret) ||
            !ceremony.TryBeginVerification())
        {
            throw new AuthException("passkey_ceremony_invalid", "This passkey ceremony is invalid or expired.", StatusCodes.Status400BadRequest);
        }

        try
        {
            var response = ParseAssertionResponse(responseJson);
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var passkey = await db.Passkeys
                .FirstOrDefaultAsync(item => item.CredentialId == response.RawId, cancellationToken)
                ?? throw new AuthException("passkey_invalid", "Passkey not found.", StatusCodes.Status401Unauthorized);
            if (passkey.UserId != ceremony.UserId)
            {
                throw new AuthException("passkey_invalid", "Passkey not found.", StatusCodes.Status401Unauthorized);
            }

            var options = AssertionOptions.FromJson(ceremony.OptionsJson);
            var result = await fido2.MakeAssertionAsync(new MakeAssertionParams
            {
                AssertionResponse = response,
                OriginalOptions = options,
                StoredPublicKey = passkey.PublicKey,
                StoredSignatureCounter = passkey.SignCount,
                IsUserHandleOwnerOfCredentialIdCallback = (args, _) =>
                    Task.FromResult(args.UserHandle.SequenceEqual(passkey.UserId.ToByteArray()))
            }, cancellationToken);

            passkey.SignCount = result.SignCount;
            passkey.LastUsedAt = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
            var owner = await db.Users.AsNoTracking()
                .FirstAsync(item => item.Id == passkey.UserId, cancellationToken);

            var code = PasskeyCeremonyStore.CreateHandoffCode();
            ceremony.AwaitHandoff(
                PasskeyCeremonyStore.HashHandoffCode(code),
                "Gib den Code aus dem Browser in der App ein.",
                passkey.Id,
                CredentialStamp(owner));
            logger.LogInformation("Passkey verified for user {UserId}; waiting for the code in the app.", ceremony.UserId);
            return code;
        }
        catch (AuthException exception)
        {
            ceremony.Fail(exception.Message);
            return null;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Passkey login failed for user {UserId}.", ceremony.UserId);
            ceremony.Fail("Die Passkey-Anmeldung ist fehlgeschlagen.");
            return null;
        }
    }

    /// <summary>
    /// Hands the session of a verified passkey sign-in to the app that knows
    /// the poll secret and types the code the browser showed.
    /// </summary>
    /// <param name="clientName">The app that claims it (<see cref="ClientNames"/>); the new session is named after it.</param>
    public async Task<AuthResponse> ClaimLoginAsync(
        Guid ceremonyId,
        PasskeyLoginClaimRequest request,
        string clientName,
        CancellationToken cancellationToken)
    {
        var ceremony = ceremonies.Get(ceremonyId);
        if (ceremony is null || ceremony.Type != PasskeyCeremonyType.Login ||
            !ceremonies.ValidatePollSecret(ceremony, request.PollSecret))
        {
            throw new AuthException("passkey_ceremony_invalid", "This passkey ceremony is invalid or expired.", StatusCodes.Status400BadRequest);
        }

        switch (ceremony.TryClaim(request.Code, PasskeyCeremonyStore.MaxHandoffFailures))
        {
            case PasskeyClaimResult.WrongCode:
                throw new AuthException("passkey_code_invalid", "The code does not match the one shown in the browser.");
            case PasskeyClaimResult.Exhausted:
                ceremonies.Remove(ceremony.Id);
                logger.LogWarning("Passkey sign-in for user {UserId} failed: too many wrong codes.", ceremony.UserId);
                throw new AuthException("passkey_ceremony_invalid", "Too many wrong codes. Start the passkey sign-in again.");
            case PasskeyClaimResult.NotAwaiting:
                throw new AuthException("passkey_ceremony_invalid", "This passkey ceremony is invalid or expired.", StatusCodes.Status400BadRequest);
        }

        if (!await IsStillValidAsync(ceremony, cancellationToken))
        {
            ceremony.Fail("Die Anmeldung gilt nicht mehr. Starte sie erneut.");
            ceremonies.Remove(ceremony.Id);
            logger.LogWarning(
                "Passkey sign-in for user {UserId} refused: the passkey was removed or the account's credentials changed after it was verified.",
                ceremony.UserId);
            throw new AuthException("passkey_ceremony_invalid", "This passkey sign-in is no longer valid. Start it again.", StatusCodes.Status400BadRequest);
        }

        AuthResponse session;
        try
        {
            session = await authService.IssueSessionAsync(ceremony.UserId, clientName, cancellationToken);
        }
        catch (Exception exception)
        {
            ceremony.Fail(exception is AuthException auth ? auth.Message : "Die Passkey-Anmeldung ist fehlgeschlagen.");
            ceremonies.Remove(ceremony.Id);
            throw;
        }

        ceremony.Complete("Anmeldung erfolgreich.");
        ceremonies.Remove(ceremony.Id);
        logger.LogInformation("Passkey login for user {UserId}.", ceremony.UserId);
        await security.NotifyAsync(
            ceremony.UserId,
            SecurityNoticeKinds.SignedIn,
            clientName,
            session.SessionId,
            session.SessionId);
        return session;
    }

    /// <summary>
    /// The passkey still exists and the account's credentials are as they
    /// were when it was verified. Up to the code typed into the app, the
    /// owner may have removed the passkey, changed or reset the password or
    /// signed out everywhere; the sign-in then belongs to someone who has
    /// been locked out in the meantime.
    /// </summary>
    private async Task<bool> IsStillValidAsync(PasskeyCeremony ceremony, CancellationToken cancellationToken)
    {
        if (ceremony.VerifiedPasskeyId is not { } passkeyId ||
            ceremony.VerifiedCredentialStamp is not { } stamp)
        {
            return false;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var owner = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == ceremony.UserId, cancellationToken);
        return owner is not null &&
            owner.BannedAt is null &&
            System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(stamp, CredentialStamp(owner)) &&
            await db.Passkeys.AnyAsync(item => item.Id == passkeyId && item.UserId == owner.Id, cancellationToken);
    }

    public async Task<IReadOnlyList<PasskeySummaryDto>> ListAsync(
        Guid userId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var items = await db.Passkeys.AsNoTracking()
            .Where(item => item.UserId == userId)
            .OrderByDescending(item => item.CreatedAt)
            .ToListAsync(cancellationToken);
        return items.Select(DtoMapper.ToPasskeySummaryDto).ToArray();
    }

    /// <param name="sessionId">The session that removes it; its device does not show the notice.</param>
    public async Task DeleteAsync(Guid userId, Guid sessionId, Guid passkeyId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var nickname = await db.Passkeys.AsNoTracking()
            .Where(item => item.UserId == userId && item.Id == passkeyId)
            .Select(item => item.Nickname)
            .FirstOrDefaultAsync(cancellationToken);
        var count = await db.Passkeys
            .Where(item => item.UserId == userId && item.Id == passkeyId)
            .ExecuteDeleteAsync(cancellationToken);
        if (count > 0)
        {
            logger.LogInformation("Passkey {PasskeyId} removed by user {UserId}.", passkeyId, userId);

            // Gone: a notice that it was added asks nothing any more.
            await security.ResolveAsync(userId, SecurityNoticeKinds.PasskeyAdded, [passkeyId]);
            await security.NotifyAsync(
                userId,
                SecurityNoticeKinds.PasskeyRemoved,
                nickname,
                passkeyId,
                sessionId);
        }
    }

    public PasskeyStatusDto? GetRegistrationStatus(
        Guid ceremonyId,
        string? pollSecret,
        Guid actorId)
    {
        var ceremony = ceremonies.Get(ceremonyId);
        if (ceremony is null || ceremony.Type != PasskeyCeremonyType.Register ||
            ceremony.UserId != actorId || !ceremonies.ValidatePollSecret(ceremony, pollSecret))
        {
            return null;
        }

        return ceremonies.ToStatus(ceremony, consume: ceremony.IsFinished);
    }

    public PasskeyStatusDto? GetLoginStatus(
        Guid ceremonyId,
        string? pollSecret)
    {
        var ceremony = ceremonies.Get(ceremonyId);
        if (ceremony is null || ceremony.Type != PasskeyCeremonyType.Login ||
            !ceremonies.ValidatePollSecret(ceremony, pollSecret))
        {
            return null;
        }

        return ceremonies.ToStatus(ceremony, consume: ceremony.IsFinished);
    }

    private static AuthenticatorAttestationRawResponse ParseAttestationResponse(string json)
    {
        using var document = JsonDocument.Parse(json, JsonDocumentOptions);
        var root = document.RootElement;
        var response = root.GetProperty("response");
        var transports = new List<AuthenticatorTransport>();
        if (response.TryGetProperty("transports", out var transportsElement) &&
            transportsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var transport in transportsElement.EnumerateArray())
            {
                if (transport.ValueKind == JsonValueKind.String &&
                    TryParseTransport(transport.GetString(), out var parsed))
                {
                    transports.Add(parsed);
                }
            }
        }

        return new AuthenticatorAttestationRawResponse
        {
            Id = root.GetProperty("id").GetString() ?? string.Empty,
            RawId = FromBase64Url(root.GetProperty("rawId").GetString()),
            Type = PublicKey,
            Response = new AuthenticatorAttestationRawResponse.AttestationResponse
            {
                AttestationObject = FromBase64Url(response.GetProperty("attestationObject").GetString()),
                ClientDataJson = FromBase64Url(response.GetProperty("clientDataJSON").GetString()),
                Transports = transports.ToArray()
            },
            ClientExtensionResults = new AuthenticationExtensionsClientOutputs()
        };
    }

    private static AuthenticatorAssertionRawResponse ParseAssertionResponse(string json)
    {
        using var document = JsonDocument.Parse(json, JsonDocumentOptions);
        var root = document.RootElement;
        var response = root.GetProperty("response");
        var rawId = FromBase64Url(root.GetProperty("rawId").GetString());
        return new AuthenticatorAssertionRawResponse
        {
            Id = root.GetProperty("id").GetString() ?? string.Empty,
            RawId = rawId,
            Type = PublicKey,
            Response = new AuthenticatorAssertionRawResponse.AssertionResponse
            {
                AuthenticatorData = FromBase64Url(response.GetProperty("authenticatorData").GetString()),
                Signature = FromBase64Url(response.GetProperty("signature").GetString()),
                ClientDataJson = FromBase64Url(response.GetProperty("clientDataJSON").GetString()),
                UserHandle = response.TryGetProperty("userHandle", out var handle) &&
                             handle.ValueKind == JsonValueKind.String
                    ? FromBase64Url(handle.GetString())
                    : null
            },
            ClientExtensionResults = new AuthenticationExtensionsClientOutputs()
        };
    }

    /// <summary>WebAuthn's JSON form carries every binary field as base64url.</summary>
    private static byte[] FromBase64Url(string? value) =>
        string.IsNullOrWhiteSpace(value) ? [] : System.Buffers.Text.Base64Url.DecodeFromChars(value);

    private static AuthenticatorTransport[] ParseTransports(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(item => TryParseTransport(item, out var parsed) ? parsed : (AuthenticatorTransport?)null)
            .Where(item => item is not null)
            .Select(item => item!.Value)
            .ToArray();

    private static bool TryParseTransport(string? value, out AuthenticatorTransport transport)
    {
        transport = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return Enum.TryParse(value.Replace("-", string.Empty), true, out transport);
    }
}

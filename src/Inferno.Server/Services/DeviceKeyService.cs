using Microsoft.EntityFrameworkCore;
using Inferno.Server.Auth;
using Inferno.Server.Data;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Inferno.Shared.Validation;

namespace Inferno.Server.Services;

public sealed class DeviceKeyService(
    IDbContextFactory<InfernoDbContext> dbFactory,
    TimeProvider timeProvider,
    ILogger<DeviceKeyService> logger)
{
    public const int MaxDevicesPerUser = 10;

    /// <summary>
    /// Device keys an account may have registered in total, revoked ones
    /// included. Revoked keys stay for verifying old signatures, so without a
    /// bound, register-then-revoke would grow the table and every key
    /// listing of the account without end.
    /// </summary>
    public const int MaxRegisteredDevicesPerUser = 200;

    public async Task<DeviceKeyDto> RegisterAsync(
        Guid userId,
        RegisterDeviceKeyRequest request,
        CancellationToken cancellationToken) =>
        (await RegisterWithOutcomeAsync(userId, request, cancellationToken)).Device;

    /// <summary>
    /// Registers or refreshes a device key. <c>Created</c> is true only for a
    /// device the account did not have before; the account's other devices
    /// are told about those.
    /// </summary>
    public async Task<(DeviceKeyDto Device, bool Created)> RegisterWithOutcomeAsync(
        Guid userId,
        RegisterDeviceKeyRequest request,
        CancellationToken cancellationToken)
    {
        if (request.DeviceId == Guid.Empty)
        {
            throw new ChatException("device_id_invalid", "The device ID is invalid.");
        }

        if (!E2eeCrypto.IsValidPublicKey(request.PublicKey))
        {
            throw new ChatException("device_key_invalid", "The device public key is invalid.");
        }

        if (!E2eeCrypto.IsValidSigningPublicKey(request.SigningPublicKey))
        {
            throw new ChatException("device_signing_key_invalid", "The device signing key is invalid.");
        }

        var name = ChatText.NormalizeSingleLine(request.Name);
        if (string.IsNullOrWhiteSpace(name))
        {
            name = "Inferno device";
        }

        if (name.Length > 48)
        {
            name = name[..48];
        }

        if (!HybridKem.IsValidKemPublicKey(request.KemPublicKey))
        {
            throw new ChatException("device_kem_key_invalid", "The device KEM key is missing or invalid.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var identityKey = await IdentityKeyOfAsync(db, userId, cancellationToken)
                          ?? await CreateIdentityAsync(db, userId, request, cancellationToken);
        if (request.IdentityKey is not null && !string.Equals(request.IdentityKey, identityKey, StringComparison.Ordinal))
        {
            // Another device was first; this one receives the identity from it.
            throw new ChatException("identity_exists", "The account already has another identity key.", StatusCodes.Status409Conflict);
        }

        var key = await db.DeviceKeys.FirstOrDefaultAsync(
            item => item.Id == request.DeviceId,
            cancellationToken);
        if (key is not null && key.UserId != userId)
        {
            throw new ChatException("device_id_invalid", "The device ID is already registered to another account.");
        }

        // A revocation must stick, and a device ID names its keys for its
        // whole life: checked before anything else, so that the app learns
        // to enrol anew rather than about a certificate.
        if (key is not null)
        {
            if (key.RevokedAt is not null)
            {
                throw new ChatException("device_revoked", "This device was revoked. Register it as a new device.");
            }

            if (!string.Equals(key.PublicKey, request.PublicKey, StringComparison.Ordinal) ||
                !string.Equals(key.SigningPublicKey, request.SigningPublicKey, StringComparison.Ordinal) ||
                !string.Equals(key.KemPublicKey, request.KemPublicKey, StringComparison.Ordinal))
            {
                throw new ChatException("device_key_mismatch", "This device ID is bound to different keys.");
            }
        }

        // Only a certificate that holds is stored: clients would refuse a
        // wrong one anyway, and the owner's other devices would keep
        // offering to confirm a device that claims to be confirmed.
        string? certificate = null;
        if (request.IdentitySignature is not null)
        {
            if (!AccountIdentityCrypto.IsCertified(
                    identityKey,
                    request.IdentitySignature,
                    userId,
                    request.DeviceId,
                    request.PublicKey,
                    request.SigningPublicKey,
                    request.KemPublicKey))
            {
                throw new ChatException("device_certificate_invalid", "The device certificate does not match the account identity.");
            }

            certificate = request.IdentitySignature;
        }

        var created = key is null;
        if (key is null)
        {
            var count = await db.DeviceKeys.CountAsync(
                item => item.UserId == userId && item.RevokedAt == null,
                cancellationToken);
            if (count >= MaxDevicesPerUser)
            {
                throw new ChatException("device_limit_reached", "Too many active devices.");
            }

            if (await db.DeviceKeys.CountAsync(item => item.UserId == userId, cancellationToken) >= MaxRegisteredDevicesPerUser &&
                (await PruneUnusedRevokedAsync(db, userId, cancellationToken) == 0 ||
                 await db.DeviceKeys.CountAsync(item => item.UserId == userId, cancellationToken) >= MaxRegisteredDevicesPerUser))
            {
                throw new ChatException("device_limit_reached", "Too many devices were registered for this account.");
            }

            key = new DeviceKey
            {
                Id = request.DeviceId,
                UserId = userId,
                Name = name,
                PublicKey = request.PublicKey,
                SigningPublicKey = request.SigningPublicKey,
                CreatedAt = timeProvider.GetUtcNow(),
                LastSeenAt = timeProvider.GetUtcNow(),
                IdentitySignature = certificate,
                KemPublicKey = request.KemPublicKey
            };
            db.DeviceKeys.Add(key);
        }
        else
        {
            key.Name = name;
            key.LastSeenAt = timeProvider.GetUtcNow();
            if (certificate is not null)
            {
                key.IdentitySignature = certificate;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Device key {DeviceId} registered for user {UserId}.", key.Id, userId);
        return (DtoMapper.ToDeviceKeyDto(key, identityKey), created);
    }

    /// <summary>
    /// The account's first device brings the identity, with its certificate
    /// for itself: an account has an identity from its first device on.
    /// </summary>
    private async Task<string> CreateIdentityAsync(
        InfernoDbContext db,
        Guid userId,
        RegisterDeviceKeyRequest request,
        CancellationToken cancellationToken)
    {
        if (!AccountIdentityCrypto.IsValidPublicKey(request.IdentityKey) ||
            !AccountIdentityCrypto.IsCertified(
                request.IdentityKey,
                request.IdentitySignature,
                userId,
                request.DeviceId,
                request.PublicKey,
                request.SigningPublicKey,
                request.KemPublicKey))
        {
            throw new ChatException("identity_required", "The account's first device has to bring the account identity.", StatusCodes.Status409Conflict);
        }

        // Conditional, so two first devices at the same time cannot both
        // believe theirs was stored.
        var created = await db.Users
            .Where(user => user.Id == userId && user.IdentityPublicKey == null)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(user => user.IdentityPublicKey, request.IdentityKey)
                    .SetProperty(user => user.IdentityCreatedAt, timeProvider.GetUtcNow()),
                cancellationToken);
        if (created == 1)
        {
            logger.LogInformation("Account identity created for user {UserId}.", userId);
        }

        return await IdentityKeyOfAsync(db, userId, cancellationToken)
               ?? throw new ChatException("user_not_found", "User not found.");
    }

    /// <summary>
    /// Removes revoked device keys of <paramref name="userId"/> that no stored
    /// encrypted message names as its sender. Revoked keys are kept so that
    /// old messages can still be verified; a key no message needs any more
    /// (its messages were deleted or expired, or it never sent one) can go.
    /// Before, the registration limit counted every key ever registered and
    /// was never cleaned, so an account that had reinstalled often enough
    /// could not register a device again.
    /// </summary>
    /// <returns>The number of keys removed.</returns>
    internal static async Task<int> PruneUnusedRevokedAsync(
        InfernoDbContext db,
        Guid userId,
        CancellationToken cancellationToken)
    {
        var revoked = await db.DeviceKeys
            .Where(item => item.UserId == userId && item.RevokedAt != null)
            .Select(item => item.Id)
            .ToListAsync(cancellationToken);
        if (revoked.Count == 0)
        {
            return 0;
        }

        var inUse = new HashSet<Guid>();
        await foreach (var envelope in db.Messages.AsNoTracking()
                           .Where(message => message.AuthorId == userId && message.EncryptedContent != null)
                           .Select(message => message.EncryptedContent!)
                           .AsAsyncEnumerable()
                           .WithCancellation(cancellationToken))
        {
            AddSender(envelope, inUse);
        }

        await foreach (var envelope in db.DirectMessages.AsNoTracking()
                           .Where(message => message.AuthorId == userId && message.EncryptedContent != null)
                           .Select(message => message.EncryptedContent!)
                           .AsAsyncEnumerable()
                           .WithCancellation(cancellationToken))
        {
            AddSender(envelope, inUse);
        }

        var unused = revoked.Where(id => !inUse.Contains(id)).ToArray();
        if (unused.Length == 0)
        {
            return 0;
        }

        return await db.DeviceKeys
            .Where(item => item.UserId == userId && item.RevokedAt != null && unused.Contains(item.Id))
            .ExecuteDeleteAsync(cancellationToken);

        static void AddSender(string envelope, HashSet<Guid> inUse)
        {
            if (E2eeCrypto.TryGetSenderDeviceId(envelope, out var deviceId))
            {
                inUse.Add(deviceId);
            }
        }
    }

    public async Task<IReadOnlyList<DeviceKeyDto>> GetMineAsync(
        Guid userId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var keys = await db.DeviceKeys.AsNoTracking()
            .Where(item => item.UserId == userId && item.RevokedAt == null)
            .OrderByDescending(item => item.LastSeenAt)
            .ToListAsync(cancellationToken);
        return await IdentityKeyOfAsync(db, userId, cancellationToken) is { } identityKey
            ? keys.Select(key => DtoMapper.ToDeviceKeyDto(key, identityKey)).ToArray()
            : [];
    }

    /// <param name="callerId">
    /// Who asks. Anyone but the owner gets the keys without the device names
    /// and without the time each device was last used.
    /// </param>
    public async Task<IReadOnlyList<DeviceKeyDto>> GetForUserAsync(
        Guid targetUserId,
        Guid? callerId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // Banned accounts are included on purpose. Their earlier messages
        // stay in the history, and without the author's public keys every
        // encrypted one of them became unreadable for all members.
        if (!await db.Users.AsNoTracking().AnyAsync(user => user.Id == targetUserId, cancellationToken))
        {
            throw new ChatException("user_not_found", "User not found.");
        }

        // Historical encrypted messages need the public keys of revoked devices
        // to verify their signatures; callers filter active keys for new messages.
        var keys = await db.DeviceKeys.AsNoTracking()
            .Where(item => item.UserId == targetUserId)
            .OrderBy(item => item.RevokedAt == null ? 0 : 1)
            .ThenByDescending(item => item.LastSeenAt)
            .ToListAsync(cancellationToken);
        var own = callerId == targetUserId;
        if (await IdentityKeyOfAsync(db, targetUserId, cancellationToken) is not { } identityKey)
        {
            return [];
        }

        return keys
            .Select(key => DtoMapper.ToDeviceKeyDto(key, identityKey))
            .Select(key => own ? key : key with { Name = string.Empty, LastSeenAt = key.CreatedAt })
            .ToArray();
    }

    public async Task<IReadOnlyList<ChannelDeviceKeyDto>> GetForUsersAsync(
        IReadOnlyList<Guid> userIds,
        CancellationToken cancellationToken)
    {
        if (userIds.Count == 0)
        {
            return [];
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var keys = await db.DeviceKeys.AsNoTracking()
            .Where(key => userIds.Contains(key.UserId) && key.RevokedAt == null)
            .OrderBy(key => key.UserId)
            .ThenByDescending(key => key.LastSeenAt)
            .ToListAsync(cancellationToken);
        var identities = await IdentityKeysOfAsync(db, userIds, cancellationToken);
        return Listed(keys, identities);
    }

    public async Task<IReadOnlyList<ChannelDeviceKeyDto>> GetForChannelAsync(
        Guid actorId,
        Guid channelId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var channel = await db.Channels.AsNoTracking()
            .Include(item => item.Members)
            .FirstOrDefaultAsync(item => item.Id == channelId, cancellationToken)
            ?? throw new ChatException("channel_not_found", "Channel not found.");
        if (!channel.IsPrivate)
        {
            throw new ChatException("e2ee_public_room_unsupported", "E2EE is only available for private rooms.");
        }

        if (channel.OwnerId != actorId &&
            channel.Members.All(member => member.UserId != actorId))
        {
            throw new ChatException("forbidden", "You are not a member of this room.");
        }

        var memberIds = channel.Members.Select(member => member.UserId).ToHashSet();
        if (channel.OwnerId is { } ownerId)
        {
            memberIds.Add(ownerId);
        }

        var keys = await db.DeviceKeys.AsNoTracking()
            .Where(key => memberIds.Contains(key.UserId) && key.RevokedAt == null)
            .OrderBy(key => key.UserId)
            .ThenByDescending(key => key.LastSeenAt)
            .ToListAsync(cancellationToken);
        var identities = await IdentityKeysOfAsync(db, memberIds, cancellationToken);
        return Listed(keys, identities);
    }

    /// <summary>
    /// Replaces the account identity, for an owner who lost every device
    /// that held it (or who puts back the one a device still holds). The
    /// certificates of the previous identity are dropped; the calling device
    /// is certified by the new one. Contacts are asked to confirm.
    /// </summary>
    /// <returns>True when the identity changed.</returns>
    public async Task<bool> ReplaceIdentityAsync(
        Guid userId,
        ReplaceAccountIdentityRequest request,
        CancellationToken cancellationToken)
    {
        if (!AccountIdentityCrypto.IsValidPublicKey(request.PublicKey))
        {
            throw new ChatException("identity_key_invalid", "The identity key is invalid.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var device = await db.DeviceKeys.FirstOrDefaultAsync(
                         item => item.Id == request.DeviceId && item.UserId == userId && item.RevokedAt == null,
                         cancellationToken)
                     ?? throw new ChatException("device_not_found", "Device not found.");
        if (!AccountIdentityCrypto.IsCertified(
                request.PublicKey,
                request.DeviceCertificate,
                userId,
                device.Id,
                device.PublicKey,
                device.SigningPublicKey,
                device.KemPublicKey))
        {
            throw new ChatException("device_certificate_invalid", "The device certificate does not match the account identity.");
        }

        var existing = await IdentityKeyOfAsync(db, userId, cancellationToken);
        if (string.Equals(existing, request.PublicKey, StringComparison.Ordinal))
        {
            device.IdentitySignature = request.DeviceCertificate;
            await db.SaveChangesAsync(cancellationToken);
            return false;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Users
            .Where(user => user.Id == userId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(user => user.IdentityPublicKey, request.PublicKey)
                    .SetProperty(user => user.IdentityCreatedAt, timeProvider.GetUtcNow()),
                cancellationToken);
        await db.DeviceKeys
            .Where(key => key.UserId == userId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(key => key.IdentitySignature, (string?)null), cancellationToken);
        await db.DeviceKeys
            .Where(key => key.Id == device.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(key => key.IdentitySignature, request.DeviceCertificate), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        logger.LogWarning("Account identity replaced for user {UserId}.", userId);
        return true;
    }

    /// <summary>Stores the identity certificate for one of the account's active devices.</summary>
    public async Task CertifyAsync(
        Guid userId,
        Guid deviceId,
        string signature,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var identityKey = await IdentityKeyOfAsync(db, userId, cancellationToken)
                          ?? throw new ChatException("identity_missing", "The account has no identity key yet.");
        var key = await db.DeviceKeys.FirstOrDefaultAsync(
                      item => item.Id == deviceId && item.UserId == userId && item.RevokedAt == null,
                      cancellationToken)
                  ?? throw new ChatException("device_not_found", "Device not found.");
        if (!AccountIdentityCrypto.IsCertified(identityKey, signature, userId, deviceId, key.PublicKey, key.SigningPublicKey, key.KemPublicKey))
        {
            throw new ChatException("device_certificate_invalid", "The device certificate does not match the account identity.");
        }

        key.IdentitySignature = signature;
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Replaces a device's receive keys (ECDH and ML-KEM) with new ones the
    /// account identity certified together with the device's unchanged
    /// signing key. Shares made from now on are sealed for the new keys; the
    /// device keeps the private parts of the old ones until nothing is left
    /// for them, so a copy kept by a server opens with nothing it still has.
    /// Sending the same keys again is accepted (a retry after a lost answer).
    /// </summary>
    public async Task RotateReceiveKeysAsync(
        Guid userId,
        Guid deviceId,
        RotateReceiveKeysRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null || !E2eeCrypto.IsValidPublicKey(request.PublicKey))
        {
            throw new ChatException("device_key_invalid", "The device public key is invalid.");
        }

        if (!HybridKem.IsValidKemPublicKey(request.KemPublicKey))
        {
            throw new ChatException("device_kem_key_invalid", "The device KEM key is missing or invalid.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var identityKey = await IdentityKeyOfAsync(db, userId, cancellationToken)
                          ?? throw new ChatException("identity_missing", "The account has no identity key yet.");
        var key = await db.DeviceKeys.FirstOrDefaultAsync(
                      item => item.Id == deviceId && item.UserId == userId && item.RevokedAt == null,
                      cancellationToken)
                  ?? throw new ChatException("device_not_found", "Device not found.", StatusCodes.Status404NotFound);
        if (!AccountIdentityCrypto.IsCertified(
                identityKey,
                request.IdentitySignature,
                userId,
                deviceId,
                request.PublicKey,
                key.SigningPublicKey,
                request.KemPublicKey))
        {
            throw new ChatException("device_certificate_invalid", "The device certificate does not match the account identity.");
        }

        key.PublicKey = request.PublicKey;
        key.KemPublicKey = request.KemPublicKey;
        key.IdentitySignature = request.IdentitySignature;
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Device {DeviceId} of user {UserId} has new receive keys.", deviceId, userId);
    }

    /// <summary>True for an active device of the account.</summary>
    public async Task<bool> IsActiveDeviceAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.DeviceKeys.AnyAsync(
            key => key.Id == deviceId && key.UserId == userId && key.RevokedAt == null,
            cancellationToken);
    }

    private static Task<string?> IdentityKeyOfAsync(InfernoDbContext db, Guid userId, CancellationToken cancellationToken) =>
        db.Users.AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => user.IdentityPublicKey)
            .FirstOrDefaultAsync(cancellationToken);

    private static ChannelDeviceKeyDto[] Listed(IEnumerable<DeviceKey> keys, Dictionary<Guid, string> identities) =>
        [
            .. keys.Where(key => identities.ContainsKey(key.UserId))
                .Select(key => DtoMapper.ToChannelDeviceKeyDto(key, identities[key.UserId]))
        ];

    private static async Task<Dictionary<Guid, string>> IdentityKeysOfAsync(
        InfernoDbContext db,
        IEnumerable<Guid> userIds,
        CancellationToken cancellationToken)
    {
        var ids = userIds.Distinct().ToArray();
        return await db.Users.AsNoTracking()
            .Where(user => ids.Contains(user.Id) && user.IdentityPublicKey != null)
            .ToDictionaryAsync(user => user.Id, user => user.IdentityPublicKey!, cancellationToken);
    }

    /// <summary>Revokes one of the user's devices; returns its name, or null if it already was revoked.</summary>
    public async Task<string?> RevokeAsync(
        Guid userId,
        Guid deviceId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var name = await db.DeviceKeys.AsNoTracking()
            .Where(item => item.Id == deviceId && item.UserId == userId)
            .Select(item => item.Name)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new ChatException("device_not_found", "Device not found.");

        // The revocation time must never move. Clients accept a revoked
        // device's messages sent before RevokedAt; revoking it again later
        // used to push that boundary forward, so messages a thief sent with
        // the stolen device in between turned valid.
        var now = timeProvider.GetUtcNow();
        var revoked = await db.DeviceKeys
            .Where(item => item.Id == deviceId && item.UserId == userId && item.RevokedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.RevokedAt, now), cancellationToken);
        if (revoked == 0)
        {
            return null;
        }

        logger.LogInformation("Device key {DeviceId} revoked for user {UserId}.", deviceId, userId);
        return name;
    }
}

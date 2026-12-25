using Inferno.Server.Data;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Microsoft.EntityFrameworkCore;

namespace Inferno.Server.Services;

/// <summary>
/// The vaults of the accounts (<see cref="AccountVaultCrypto"/>): sealed
/// sender keys, vault keys sealed for each device, sealed records (the
/// account's verifications) and the recovery envelope. The server keeps
/// them and hands them only to the account; it can open none of them.
/// </summary>
public sealed class VaultService(
    IDbContextFactory<InfernoDbContext> dbFactory,
    TimeProvider timeProvider,
    ILogger<VaultService> logger)
{
    public const int MaxEntriesPerRequest = 256;
    public const int MaxKeysPerQuery = 128;
    public const int MaxEntriesPerAccount = 200_000;

    public async Task PutEntriesAsync(Guid userId, PutVaultEntriesRequest request, CancellationToken cancellationToken)
    {
        if (request.Entries is not { Count: > 0 and <= MaxEntriesPerRequest } ||
            request.Entries.Any(entry => entry is null ||
                                         entry.ConversationId == Guid.Empty ||
                                         entry.SenderDeviceId == Guid.Empty ||
                                         entry.KeyId == Guid.Empty ||
                                         entry.Version <= 0 ||
                                         entry.Box?.Length != AccountVaultCrypto.EntryLength))
        {
            throw Invalid();
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await EnsureActiveDeviceAsync(db, userId, request.DeviceId, cancellationToken);
        var wanted = request.Entries
            .DistinctBy(entry => (entry.ConversationId, entry.SenderDeviceId, entry.KeyId))
            .ToArray();
        var conversations = wanted.Select(entry => entry.ConversationId).Distinct().ToArray();
        var existing = (await db.VaultEntries.AsNoTracking()
                .Where(entry => entry.UserId == userId && conversations.Contains(entry.ConversationId))
                .Select(entry => new { entry.ConversationId, entry.SenderDeviceId, entry.KeyId })
                .ToListAsync(cancellationToken))
            .Select(entry => (entry.ConversationId, entry.SenderDeviceId, entry.KeyId))
            .ToHashSet();
        var added = wanted
            .Where(entry => !existing.Contains((entry.ConversationId, entry.SenderDeviceId, entry.KeyId)))
            .ToArray();

        // The key of a disappearing conversation is gone with its messages;
        // it is not kept here, whatever a device sends.
        var keyIds = added.Select(entry => entry.KeyId).Distinct().ToArray();
        var ephemeral = (await db.SenderKeyShares.AsNoTracking()
                .Where(share => share.Ephemeral && keyIds.Contains(share.KeyId))
                .Select(share => share.KeyId)
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();
        added = added.Where(entry => !ephemeral.Contains(entry.KeyId)).ToArray();
        if (added.Length == 0)
        {
            return;
        }

        if (await db.VaultEntries.CountAsync(entry => entry.UserId == userId, cancellationToken) + added.Length > MaxEntriesPerAccount)
        {
            throw new ChatException("vault_full", "The vault of this account is full.");
        }

        var now = timeProvider.GetUtcNow();
        db.VaultEntries.AddRange(added.Select(entry => new VaultEntry
        {
            UserId = userId,
            ConversationId = entry.ConversationId,
            SenderDeviceId = entry.SenderDeviceId,
            KeyId = entry.KeyId,
            Version = entry.Version,
            Box = entry.Box,
            CreatedAt = now
        }));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Another device of the account put the same key in meanwhile;
            // an entry is the same whoever stored it first.
        }
    }

    public async Task<IReadOnlyList<VaultEntryDto>> QueryEntriesAsync(
        Guid userId,
        VaultEntryQueryRequest request,
        CancellationToken cancellationToken)
    {
        if (request.ConversationId == Guid.Empty ||
            request.Keys is not { Count: > 0 and <= MaxKeysPerQuery } ||
            request.Keys.Any(key => key is null))
        {
            throw Invalid();
        }

        var keyIds = request.Keys.Select(key => key.KeyId).Distinct().ToArray();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var entries = await db.VaultEntries.AsNoTracking()
            .Where(entry => entry.UserId == userId &&
                            entry.ConversationId == request.ConversationId &&
                            keyIds.Contains(entry.KeyId))
            .Select(entry => new VaultEntryDto(entry.ConversationId, entry.SenderDeviceId, entry.KeyId, entry.Version, entry.Box))
            .ToListAsync(cancellationToken);
        var wanted = request.Keys.Select(key => (key.SenderDeviceId, key.KeyId)).ToHashSet();
        return entries.Where(entry => wanted.Contains((entry.SenderDeviceId, entry.KeyId))).ToArray();
    }

    /// <summary>The vault keys sealed for one of the account's devices, every version.</summary>
    public async Task<IReadOnlyList<VaultKeyEnvelopeDto>> GetKeysAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.VaultKeyEnvelopes.AsNoTracking()
            .Where(envelope => envelope.UserId == userId && envelope.DeviceId == deviceId)
            .OrderBy(envelope => envelope.Version)
            .Select(envelope => new VaultKeyEnvelopeDto(envelope.Version, envelope.DeviceId, envelope.Box, envelope.Signature))
            .ToListAsync(cancellationToken);
    }

    /// <summary>The newest vault key version of the account and the devices it was sealed for (0 and none without one).</summary>
    public async Task<(int Version, IReadOnlyList<Guid> Devices)> CurrentKeyAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var version = await db.VaultKeyEnvelopes.AsNoTracking()
            .Where(envelope => envelope.UserId == userId)
            .MaxAsync(envelope => (int?)envelope.Version, cancellationToken) ?? 0;
        var devices = await db.VaultKeyEnvelopes.AsNoTracking()
            .Where(envelope => envelope.UserId == userId && envelope.Version == version)
            .Select(envelope => envelope.DeviceId)
            .ToListAsync(cancellationToken);
        return (version, devices);
    }

    /// <summary>
    /// Stores a vault key version, sealed for active devices of the account
    /// only, each envelope signed by the account identity: the next version,
    /// or envelopes of the current one for devices that have none of it. The
    /// next version comes with the record of the recovery key sealed under
    /// it (and the recovery envelope), stored in the same step: no device
    /// ever reads a vault key whose recovery envelope is sealed under a
    /// recovery key a removed device knew.
    /// </summary>
    /// <returns>The stored record of the recovery key, for a new version.</returns>
    public async Task<VaultRecordDto?> PutKeyAsync(Guid userId, PutVaultKeyRequest request, CancellationToken cancellationToken)
    {
        if (request.Version <= 0 ||
            request.Envelopes is not { Count: > 0 and <= DeviceKeyService.MaxDevicesPerUser } ||
            request.Envelopes.Any(envelope => envelope is null || envelope.Version != request.Version) ||
            request.Envelopes.Select(envelope => envelope.DeviceId).Distinct().Count() != request.Envelopes.Count)
        {
            throw Invalid();
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await EnsureActiveDeviceAsync(db, userId, request.DeviceId, cancellationToken);
        var identityKey = await db.Users.AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => user.IdentityPublicKey)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new ChatException("identity_missing", "The account has no identity yet.");
        var active = (await db.DeviceKeys.AsNoTracking()
                .Where(key => key.UserId == userId && key.RevokedAt == null)
                .Select(key => key.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();
        var current = await db.VaultKeyEnvelopes.AsNoTracking()
            .Where(envelope => envelope.UserId == userId)
            .MaxAsync(envelope => (int?)envelope.Version, cancellationToken) ?? 0;
        // The next version, or the current one for devices that have no
        // envelope of it yet (one confirmed since it was made).
        var sealedFor = request.Version == current
            ? (await db.VaultKeyEnvelopes.AsNoTracking()
                .Where(envelope => envelope.UserId == userId && envelope.Version == current)
                .Select(envelope => envelope.DeviceId)
                .ToListAsync(cancellationToken))
            .ToHashSet()
            : [];
        var isNext = request.Version == current + 1;
        if ((!isNext && (request.Version != current || current == 0)) ||
            (isNext
                ? request.Recovery is not { } recovery || recovery.DeviceId != request.DeviceId || recovery.Version != request.Version
                : request.Recovery is not null) ||
            request.Envelopes.Any(envelope => sealedFor.Contains(envelope.DeviceId)) ||
            request.Envelopes.Any(envelope =>
                !active.Contains(envelope.DeviceId) ||
                !AccountVaultCrypto.IsSignedVaultKey(identityKey, userId, envelope.DeviceId, envelope.Version, envelope.Box, envelope.Signature)))
        {
            throw Invalid();
        }

        if (request.Recovery is { } record)
        {
            await EnsureRecordWriterAsync(db, userId, VaultRecordKinds.Recovery, record, cancellationToken);
        }

        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        db.VaultKeyEnvelopes.AddRange(request.Envelopes.Select(envelope => new VaultKeyEnvelope
        {
            UserId = userId,
            Version = envelope.Version,
            DeviceId = envelope.DeviceId,
            Box = envelope.Box,
            Signature = envelope.Signature,
            CreatedAt = now
        }));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Two devices made the same version at once; the first stays.
            throw new ChatException("vault_key_conflict", "Another device made this vault key version first.", StatusCodes.Status409Conflict);
        }

        var stored = request.Recovery is { } recoveryRecord
            ? await StoreRecordAsync(db, userId, VaultRecordKinds.Recovery, recoveryRecord, now, cancellationToken)
            : null;
        await transaction.CommitAsync(cancellationToken);
        logger.LogInformation("Vault key version {Version} stored for user {UserId}.", request.Version, userId);
        return stored;
    }

    public async Task<RecoveryEnvelopeDto?> GetRecoveryAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var user = await db.Users.AsNoTracking()
            .Where(item => item.Id == userId)
            .Select(item => new { item.RecoveryEnvelope, item.RecoveryEnvelopeUpdatedAt })
            .FirstOrDefaultAsync(cancellationToken);
        return user?.RecoveryEnvelope is { } envelope
            ? new RecoveryEnvelopeDto(envelope, user.RecoveryEnvelopeUpdatedAt ?? DateTimeOffset.MinValue)
            : null;
    }

    /// <summary>The account's record of <paramref name="kind"/>, or null if there is none.</summary>
    public async Task<VaultRecordDto?> GetRecordAsync(Guid userId, string kind, CancellationToken cancellationToken)
    {
        if (!VaultRecordKinds.IsKnown(kind))
        {
            throw Invalid();
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.VaultRecords.AsNoTracking()
            .Where(record => record.UserId == userId && record.Kind == kind)
            .Select(record => new VaultRecordDto(record.Kind, record.Revision, record.Version, record.Box, record.UpdatedAt))
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Stores the next revision of the account's record of
    /// <paramref name="kind"/>: only from a confirmed device, only sealed
    /// under the account's current vault key (a removed device does not
    /// read what comes after it), and only while the stored revision is
    /// still the one the device read. Two devices that write at once do not
    /// overwrite each other: the second is told to read again. The record
    /// of the recovery key comes with the recovery envelope sealed under
    /// that key, and both are stored in one step.
    /// </summary>
    /// <returns>The stored record.</returns>
    public async Task<VaultRecordDto> PutRecordAsync(
        Guid userId,
        string kind,
        PutVaultRecordRequest request,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await EnsureRecordWriterAsync(db, userId, kind, request, cancellationToken);
        var current = await CurrentVersionAsync(db, userId, cancellationToken);
        if (request.Version != current)
        {
            throw new ChatException(
                "vault_key_outdated",
                "The record is not sealed under the account's current vault key.",
                StatusCodes.Status409Conflict);
        }

        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var stored = await StoreRecordAsync(db, userId, kind, request, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return stored;
    }

    /// <summary>
    /// The checks every record write passes: a known kind, a box of the
    /// right shape, the recovery envelope with exactly the record of the
    /// recovery key, from an active device the account's identity confirmed.
    /// </summary>
    private static async Task EnsureRecordWriterAsync(
        InfernoDbContext db,
        Guid userId,
        string kind,
        PutVaultRecordRequest request,
        CancellationToken cancellationToken)
    {
        if (!VaultRecordKinds.IsKnown(kind) ||
            request.ExpectedRevision is < 0 or long.MaxValue ||
            request.Version <= 0 ||
            !AccountVaultCrypto.IsRecordBox(request.Box) ||
            (kind == VaultRecordKinds.Recovery
                ? request.RecoveryEnvelope is not { Length: > 0 and <= AccountVaultCrypto.MaxBundleLength }
                : request.RecoveryEnvelope is not null))
        {
            throw Invalid();
        }

        var device = await EnsureActiveDeviceAsync(db, userId, request.DeviceId, cancellationToken);
        if (device.IdentitySignature is null)
        {
            throw new ChatException("device_not_certified", "Only a confirmed device can change the vault's records.", StatusCodes.Status403Forbidden);
        }
    }

    /// <summary>The next revision of a record (and, for the recovery key, its envelope), inside the caller's transaction.</summary>
    private async Task<VaultRecordDto> StoreRecordAsync(
        InfernoDbContext db,
        Guid userId,
        string kind,
        PutVaultRecordRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var revision = request.ExpectedRevision + 1;
        if (request.ExpectedRevision == 0)
        {
            if (await db.VaultRecords.AnyAsync(record => record.UserId == userId && record.Kind == kind, cancellationToken))
            {
                throw RecordOutdated();
            }

            db.VaultRecords.Add(new VaultRecord
            {
                UserId = userId,
                Kind = kind,
                Revision = revision,
                Version = request.Version,
                Box = request.Box,
                UpdatedAt = now
            });
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Another device of the account stored the first one meanwhile.
                throw RecordOutdated();
            }
        }
        else
        {
            // Conditional, so that of two writes on the same revision only one counts.
            var updated = await db.VaultRecords
                .Where(record => record.UserId == userId && record.Kind == kind && record.Revision == request.ExpectedRevision)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(record => record.Revision, revision)
                        .SetProperty(record => record.Version, request.Version)
                        .SetProperty(record => record.Box, request.Box)
                        .SetProperty(record => record.UpdatedAt, now),
                    cancellationToken);
            if (updated == 0)
            {
                throw RecordOutdated();
            }
        }

        if (kind == VaultRecordKinds.Recovery)
        {
            await db.Users
                .Where(user => user.Id == userId)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(user => user.RecoveryEnvelope, request.RecoveryEnvelope)
                        .SetProperty(user => user.RecoveryEnvelopeUpdatedAt, now),
                    cancellationToken);
        }

        return new VaultRecordDto(kind, revision, request.Version, request.Box, now);
    }

    private static async Task<int> CurrentVersionAsync(InfernoDbContext db, Guid userId, CancellationToken cancellationToken) =>
        await db.VaultKeyEnvelopes.AsNoTracking()
            .Where(envelope => envelope.UserId == userId)
            .MaxAsync(envelope => (int?)envelope.Version, cancellationToken) ?? 0;

    /// <summary>
    /// Removes entries no device can need any more: those of conversations
    /// that are gone, and those of keys that no stored message or reaction
    /// names and under which no device writes any more (stored longer ago
    /// than <see cref="SenderKeyService.MaxKeyUse"/>), as for the shares.
    /// </summary>
    /// <returns>The number of entries removed.</returns>
    public async Task<int> CleanupAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var conversations = await db.VaultEntries.AsNoTracking()
            .Select(entry => entry.ConversationId)
            .Distinct()
            .ToListAsync(cancellationToken);
        var goneConversations = await SenderKeyService.GoneConversationsAsync(db, conversations, cancellationToken);
        var removed = goneConversations.Count == 0
            ? 0
            : await db.VaultEntries
                .Where(entry => goneConversations.Contains(entry.ConversationId))
                .ExecuteDeleteAsync(cancellationToken);

        var cutoff = now - SenderKeyService.MaxKeyUse;
        Guid? after = null;
        while (true)
        {
            var page = db.VaultEntries.AsNoTracking().Select(entry => entry.KeyId);
            if (after is { } last)
            {
                page = page.Where(keyId => keyId.CompareTo(last) > 0);
            }

            var keyIds = await page.Distinct().OrderBy(keyId => keyId).Take(SenderKeyService.CleanupPageSize).ToListAsync(cancellationToken);
            if (keyIds.Count == 0)
            {
                break;
            }

            var unreferenced = await SenderKeyService.UnreferencedAsync(db, keyIds, cancellationToken);
            if (unreferenced.Count > 0)
            {
                removed += await db.VaultEntries
                    .Where(entry => unreferenced.Contains(entry.KeyId) &&
                                    entry.CreatedAt < cutoff &&
                                    !db.Messages.Any(message => message.SenderKeyId == entry.KeyId) &&
                                    !db.DirectMessages.Any(message => message.SenderKeyId == entry.KeyId) &&
                                    !db.MessageReactions.Any(reaction => reaction.SenderKeyId == entry.KeyId))
                    .ExecuteDeleteAsync(cancellationToken);
            }

            if (keyIds.Count < SenderKeyService.CleanupPageSize)
            {
                break;
            }

            after = keyIds[^1];
        }

        if (removed > 0)
        {
            logger.LogInformation("Removed {Count} vault entries that no device needs any more.", removed);
        }

        return removed;
    }

    private static async Task<DeviceKey> EnsureActiveDeviceAsync(
        InfernoDbContext db,
        Guid userId,
        Guid deviceId,
        CancellationToken cancellationToken) =>
        await db.DeviceKeys.AsNoTracking().FirstOrDefaultAsync(
            key => key.Id == deviceId && key.UserId == userId && key.RevokedAt == null,
            cancellationToken)
        ?? throw new ChatException("device_not_found", "Device not found.");

    private static ChatException Invalid() => new("vault_request_invalid", "The vault request is invalid.");

    private static ChatException RecordOutdated() => new(
        "vault_record_outdated",
        "The record was changed meanwhile; read it again.",
        StatusCodes.Status409Conflict);
}

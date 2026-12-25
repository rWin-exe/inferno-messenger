using Microsoft.EntityFrameworkCore;
using Inferno.Server.Data;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.Server.Services;

/// <summary>
/// Keeps the shares of E2EE v2 sender keys: a sending device's key for a
/// conversation, wrapped for each device that may read there. The server
/// cannot open a share. It checks who may leave one (a member of the
/// conversation, for devices of members) and hands each device its own.
/// </summary>
public sealed class SenderKeyService(
    IDbContextFactory<InfernoDbContext> dbFactory,
    TimeProvider timeProvider,
    ILogger<SenderKeyService> logger)
{
    public const int MaxSharesPerRequest = 256;
    public const int MaxSharesPerKey = 4096;
    public const int MaxKeysPerQuery = 256;
    public const int MaxDevicesPerQuery = 64;

    /// <summary>Shares one listing of a device's shares returns at most.</summary>
    public const int MaxSharesPerPage = 200;

    /// <summary>
    /// How long a client writes under one sender key at most, with a
    /// margin: until then a key that no stored message names (any more)
    /// can still get one, and its shares and vault entries stay.
    /// </summary>
    public static readonly TimeSpan MaxKeyUse = TimeSpan.FromDays(8);

    /// <summary>
    /// <see cref="MaxKeyUse"/> for a key of a disappearing conversation:
    /// <see cref="InfernoDisappearing.MaxKeyLifetime"/> and an hour for a
    /// message still on its way.
    /// </summary>
    public static readonly TimeSpan MaxEphemeralKeyUse = InfernoDisappearing.MaxKeyLifetime + TimeSpan.FromHours(1);

    /// <summary>Keys the cleanup looks at in one step.</summary>
    internal const int CleanupPageSize = 500;

    /// <summary>New sender keys one account may store for one conversation within <see cref="NewKeyWindow"/>.</summary>
    public const int MaxNewKeysPerWindow = 60;
    public static readonly TimeSpan NewKeyWindow = TimeSpan.FromHours(1);

    public async Task PutAsync(Guid userId, PutSenderKeyRequest request, CancellationToken cancellationToken)
    {
        if (request.ConversationId == Guid.Empty || request.KeyId == Guid.Empty || request.SenderDeviceId == Guid.Empty ||
            request.Shares is not { Count: > 0 and <= MaxSharesPerRequest } ||
            request.Shares.Any(share => share is null || share.RecipientDeviceId == Guid.Empty ||
                                        share.Share?.Length != E2eeV2Crypto.ShareLength) ||
            request.Shares.Select(share => share.RecipientDeviceId).Distinct().Count() != request.Shares.Count)
        {
            throw Invalid();
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (!await db.DeviceKeys.AsNoTracking().AnyAsync(
                key => key.Id == request.SenderDeviceId && key.UserId == userId && key.RevokedAt == null,
                cancellationToken))
        {
            throw Invalid();
        }

        var participants = await ParticipantsAsync(db, request.ConversationId, cancellationToken);
        if (participants is null || !participants.Contains(userId))
        {
            throw new ChatException("conversation_not_found", "The conversation is not available.", StatusCodes.Status404NotFound);
        }

        // Only for devices of the people in the conversation: nothing
        // else has a use for a share, and the table is no general store.
        var recipientIds = request.Shares.Select(share => share.RecipientDeviceId).ToArray();
        var owners = await db.DeviceKeys.AsNoTracking()
            .Where(key => recipientIds.Contains(key.Id))
            .Select(key => new { key.Id, key.UserId })
            .ToDictionaryAsync(key => key.Id, key => key.UserId, cancellationToken);
        if (recipientIds.Any(id => !owners.TryGetValue(id, out var owner) || !participants.Contains(owner)))
        {
            throw Invalid();
        }

        // A key id belongs to the device and conversation that used it
        // first; nobody else adds to it. Whether it is the key of a
        // disappearing conversation is settled with its first part, too.
        var existing = await db.SenderKeyShares.AsNoTracking()
            .Where(share => share.KeyId == request.KeyId)
            .Select(share => new
            {
                share.ConversationId,
                share.SenderUserId,
                share.SenderDeviceId,
                share.RecipientDeviceId,
                share.Ephemeral
            })
            .ToListAsync(cancellationToken);
        if (existing.Any(share => share.ConversationId != request.ConversationId ||
                                  share.SenderUserId != userId ||
                                  share.SenderDeviceId != request.SenderDeviceId ||
                                  share.Ephemeral != request.Ephemeral) ||
            existing.Count + request.Shares.Count > MaxSharesPerKey)
        {
            throw Invalid();
        }

        var known = existing.Select(share => share.RecipientDeviceId).ToHashSet();
        var now = timeProvider.GetUtcNow();
        if (existing.Count == 0)
        {
            // A client makes a new key when it starts and when the
            // readers change. Far more than that is somebody filling
            // the table.
            var since = now - NewKeyWindow;
            var recent = await db.SenderKeyShares.AsNoTracking()
                .Where(share => share.ConversationId == request.ConversationId &&
                                share.SenderUserId == userId &&
                                share.CreatedAt > since)
                .Select(share => share.KeyId)
                .Distinct()
                .CountAsync(cancellationToken);
            if (recent >= MaxNewKeysPerWindow)
            {
                throw new ChatException(
                    "rate_limited",
                    "Too many new sender keys for this conversation. Try again later.",
                    StatusCodes.Status429TooManyRequests);
            }
        }

        foreach (var share in request.Shares.Where(share => !known.Contains(share.RecipientDeviceId)))
        {
            db.SenderKeyShares.Add(new SenderKeyShare
            {
                KeyId = request.KeyId,
                ConversationId = request.ConversationId,
                SenderUserId = userId,
                SenderDeviceId = request.SenderDeviceId,
                RecipientUserId = owners[share.RecipientDeviceId],
                RecipientDeviceId = share.RecipientDeviceId,
                Share = share.Share,
                Ephemeral = request.Ephemeral,
                CreatedAt = now
            });
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception)
        {
            // The same part arrived twice at once; the first one stands.
            logger.LogDebug(exception, "Shares of sender key {KeyId} were stored concurrently.", request.KeyId);
        }
    }

    public async Task<IReadOnlyList<SenderKeyShareResult>> QueryAsync(
        Guid userId,
        SenderKeyQueryRequest request,
        CancellationToken cancellationToken)
    {
        if (request.ConversationId == Guid.Empty ||
            request.Keys is not { Count: > 0 and <= MaxKeysPerQuery } ||
            request.DeviceIds is not { Count: > 0 and <= MaxDevicesPerQuery } ||
            request.Keys.Any(key => key is null))
        {
            throw Invalid();
        }

        var keyIds = request.Keys.Select(key => key.KeyId).Distinct().ToArray();
        var deviceIds = request.DeviceIds.Distinct().ToArray();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);

        // Whoever left or was removed gets nothing more of the
        // conversation, a key they never fetched included.
        var participants = await ParticipantsAsync(db, request.ConversationId, cancellationToken);
        if (participants is null || !participants.Contains(userId))
        {
            return [];
        }

        var shares = await db.SenderKeyShares.AsNoTracking()
            .Where(share => share.ConversationId == request.ConversationId &&
                            share.RecipientUserId == userId &&
                            keyIds.Contains(share.KeyId) &&
                            deviceIds.Contains(share.RecipientDeviceId))
            .OrderBy(share => share.Id)
            .Select(share => new SenderKeyShareResult(share.SenderDeviceId, share.KeyId, share.RecipientDeviceId, share.Share, share.Ephemeral))
            .ToListAsync(cancellationToken);
        var wanted = request.Keys.Select(key => (key.SenderDeviceId, key.KeyId)).ToHashSet();
        return shares.Where(share => wanted.Contains((share.SenderDeviceId, share.KeyId))).ToArray();
    }

    /// <summary>
    /// Removes shares no device can need any more: those of conversations
    /// and accounts that are gone, and those of keys that no stored message
    /// or reaction names and under which no device writes any more (older
    /// than <see cref="MaxKeyUse"/>, <see cref="MaxEphemeralKeyUse"/> for a
    /// key of a disappearing conversation). Messages go when they disappear,
    /// are deleted or reach the retention; their keys follow the last of
    /// them. Everything is looked up per conversation, account or key, and
    /// the deletes are short: the table is large, and writers wait while one
    /// runs.
    /// </summary>
    /// <returns>The number of shares removed.</returns>
    public async Task<int> CleanupAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var conversations = await db.SenderKeyShares.AsNoTracking()
            .Select(share => share.ConversationId)
            .Distinct()
            .ToListAsync(cancellationToken);
        var goneConversations = await GoneConversationsAsync(db, conversations, cancellationToken);
        var removed = goneConversations.Count == 0
            ? 0
            : await db.SenderKeyShares
                .Where(share => goneConversations.Contains(share.ConversationId))
                .ExecuteDeleteAsync(cancellationToken);

        // An account that is gone reads nothing any more.
        var recipients = await db.SenderKeyShares.AsNoTracking()
            .Select(share => share.RecipientUserId)
            .Distinct()
            .ToListAsync(cancellationToken);
        var existingRecipients = (await db.Users.AsNoTracking()
                .Where(user => recipients.Contains(user.Id))
                .Select(user => user.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();
        var goneRecipients = recipients.Where(id => !existingRecipients.Contains(id)).ToArray();
        if (goneRecipients.Length > 0)
        {
            removed += await db.SenderKeyShares
                .Where(share => goneRecipients.Contains(share.RecipientUserId))
                .ExecuteDeleteAsync(cancellationToken);
        }

        var ordinaryCutoff = now - MaxKeyUse;
        var ephemeralCutoff = now - MaxEphemeralKeyUse;
        Guid? after = null;
        while (true)
        {
            var page = db.SenderKeyShares.AsNoTracking().Select(share => share.KeyId);
            if (after is { } last)
            {
                page = page.Where(keyId => keyId.CompareTo(last) > 0);
            }

            var keyIds = await page.Distinct().OrderBy(keyId => keyId).Take(CleanupPageSize).ToListAsync(cancellationToken);
            if (keyIds.Count == 0)
            {
                break;
            }

            var unreferenced = await UnreferencedAsync(db, keyIds, cancellationToken);
            if (unreferenced.Count > 0)
            {
                // The conditions once more: a message under one of these
                // keys may have arrived since they were looked up.
                removed += await db.SenderKeyShares
                    .Where(share => unreferenced.Contains(share.KeyId) &&
                                    ((share.Ephemeral && share.CreatedAt < ephemeralCutoff) ||
                                     (!share.Ephemeral && share.CreatedAt < ordinaryCutoff)) &&
                                    !db.Messages.Any(message => message.SenderKeyId == share.KeyId) &&
                                    !db.DirectMessages.Any(message => message.SenderKeyId == share.KeyId) &&
                                    !db.MessageReactions.Any(reaction => reaction.SenderKeyId == share.KeyId))
                    .ExecuteDeleteAsync(cancellationToken);
            }

            if (keyIds.Count < CleanupPageSize)
            {
                break;
            }

            after = keyIds[^1];
        }

        if (removed > 0)
        {
            logger.LogInformation("Removed {Count} sender key shares that no device needs any more.", removed);
        }

        return removed;
    }

    /// <summary>The keys among <paramref name="keyIds"/> that no stored message or reaction names.</summary>
    internal static async Task<List<Guid>> UnreferencedAsync(
        InfernoDbContext db,
        IReadOnlyCollection<Guid> keyIds,
        CancellationToken cancellationToken)
    {
        var referenced = (await db.Messages.AsNoTracking()
                .Where(message => message.SenderKeyId != null && keyIds.Contains(message.SenderKeyId.Value))
                .Select(message => message.SenderKeyId!.Value)
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();
        referenced.UnionWith(await db.DirectMessages.AsNoTracking()
            .Where(message => message.SenderKeyId != null && keyIds.Contains(message.SenderKeyId.Value))
            .Select(message => message.SenderKeyId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken));
        referenced.UnionWith(await db.MessageReactions.AsNoTracking()
            .Where(reaction => reaction.SenderKeyId != null && keyIds.Contains(reaction.SenderKeyId.Value))
            .Select(reaction => reaction.SenderKeyId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken));
        return keyIds.Where(keyId => !referenced.Contains(keyId)).ToList();
    }

    /// <summary>The conversations among <paramref name="conversationIds"/> that are neither a room nor a whisper any more.</summary>
    internal static async Task<List<Guid>> GoneConversationsAsync(
        InfernoDbContext db,
        IReadOnlyCollection<Guid> conversationIds,
        CancellationToken cancellationToken)
    {
        if (conversationIds.Count == 0)
        {
            return [];
        }

        var existing = (await db.Channels.AsNoTracking()
                .Where(channel => conversationIds.Contains(channel.Id))
                .Select(channel => channel.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();
        existing.UnionWith(await db.DirectConversations.AsNoTracking()
            .Where(conversation => conversationIds.Contains(conversation.Id))
            .Select(conversation => conversation.Id)
            .ToListAsync(cancellationToken));
        return conversationIds.Where(id => !existing.Contains(id)).ToList();
    }

    /// <summary>The accounts of a whisper or a private room; null if there is no such conversation.</summary>
    private static async Task<HashSet<Guid>?> ParticipantsAsync(
        InfernoDbContext db,
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        var whisper = await db.DirectConversations.AsNoTracking()
            .Where(conversation => conversation.Id == conversationId)
            .Select(conversation => new { conversation.UserLowId, conversation.UserHighId })
            .FirstOrDefaultAsync(cancellationToken);
        if (whisper is not null)
        {
            return [whisper.UserLowId, whisper.UserHighId];
        }

        var room = await db.Channels.AsNoTracking()
            .Where(channel => channel.Id == conversationId && channel.IsPrivate)
            .Select(channel => new { channel.OwnerId })
            .FirstOrDefaultAsync(cancellationToken);
        if (room is null)
        {
            return null;
        }

        var members = await db.ChannelMembers.AsNoTracking()
            .Where(member => member.ChannelId == conversationId)
            .Select(member => member.UserId)
            .ToListAsync(cancellationToken);
        var participants = members.ToHashSet();
        if (room.OwnerId is { } owner)
        {
            participants.Add(owner);
        }

        return participants;
    }

    /// <summary>
    /// The shares held for one of the account's devices, oldest first, of
    /// conversations the account is still in (as in <see cref="QueryAsync"/>:
    /// whoever left gets nothing more). A device goes through them to keep
    /// what it needs in the vault and to learn when an earlier receive key
    /// has nothing left to open.
    /// </summary>
    public async Task<IReadOnlyList<DeviceShareDto>> ListForDeviceAsync(
        Guid userId,
        Guid deviceId,
        long after,
        int limit,
        CancellationToken cancellationToken)
    {
        limit = Math.Clamp(limit, 1, MaxSharesPerPage);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await RequireOwnDeviceAsync(db, userId, deviceId, cancellationToken);
        var shares = await db.SenderKeyShares.AsNoTracking()
            .Where(share => share.RecipientDeviceId == deviceId &&
                            share.RecipientUserId == userId &&
                            share.Id > after &&
                            (db.DirectConversations.Any(conversation =>
                                 conversation.Id == share.ConversationId &&
                                 (conversation.UserLowId == userId || conversation.UserHighId == userId)) ||
                             db.Channels.Any(channel =>
                                 channel.Id == share.ConversationId &&
                                 channel.IsPrivate &&
                                 (channel.OwnerId == userId ||
                                  db.ChannelMembers.Any(member => member.ChannelId == channel.Id && member.UserId == userId)))))
            .OrderBy(share => share.Id)
            .Take(limit)
            .Select(share => new
            {
                share.Id,
                share.ConversationId,
                share.SenderUserId,
                share.SenderDeviceId,
                share.KeyId,
                share.Share,
                share.Ephemeral,
                IsWhisper = db.DirectConversations.Any(conversation => conversation.Id == share.ConversationId)
            })
            .ToListAsync(cancellationToken);
        return shares
            .Select(share => new DeviceShareDto(
                share.Id,
                share.ConversationId,
                share.IsWhisper,
                share.SenderUserId,
                share.SenderDeviceId,
                share.KeyId,
                share.Share,
                share.Ephemeral))
            .ToArray();
    }

    /// <summary>
    /// Removes shares one of the account's devices no longer needs: their
    /// keys are in the account's vault (or the share opens with none of the
    /// device's keys). Only that device's own shares go.
    /// </summary>
    /// <returns>The number of shares removed.</returns>
    public async Task<int> ReleaseForDeviceAsync(
        Guid userId,
        Guid deviceId,
        ReleaseSharesRequest request,
        CancellationToken cancellationToken)
    {
        if (request?.Keys is not { Count: > 0 and <= MaxKeysPerQuery } || request.Keys.Any(key => key is null))
        {
            throw Invalid();
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await RequireOwnDeviceAsync(db, userId, deviceId, cancellationToken);
        var keyIds = request.Keys.Select(key => key.KeyId).Distinct().ToArray();
        var wanted = request.Keys.Select(key => (key.SenderDeviceId, key.KeyId)).ToHashSet();
        var candidates = await db.SenderKeyShares
            .Where(share => share.RecipientDeviceId == deviceId &&
                            share.RecipientUserId == userId &&
                            keyIds.Contains(share.KeyId))
            .ToListAsync(cancellationToken);
        var released = candidates.Where(share => wanted.Contains((share.SenderDeviceId, share.KeyId))).ToArray();
        if (released.Length > 0)
        {
            db.SenderKeyShares.RemoveRange(released);
            await db.SaveChangesAsync(cancellationToken);
        }

        return released.Length;
    }

    private static async Task RequireOwnDeviceAsync(InfernoDbContext db, Guid userId, Guid deviceId, CancellationToken cancellationToken)
    {
        if (!await db.DeviceKeys.AsNoTracking().AnyAsync(
                key => key.Id == deviceId && key.UserId == userId && key.RevokedAt == null,
                cancellationToken))
        {
            throw new ChatException("device_not_found", "Device not found.", StatusCodes.Status404NotFound);
        }
    }

    private static ChatException Invalid() => new("sender_key_invalid", "The sender key shares are invalid.");
}

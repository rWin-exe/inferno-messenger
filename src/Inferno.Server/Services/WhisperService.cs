using Microsoft.EntityFrameworkCore;
using Inferno.Server.Auth;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Validation;

namespace Inferno.Server.Services;

public sealed record WhisperDelivery(
    WhisperMessageDto Message,
    Guid OtherUserId);

public sealed record WhisperEncryptedReactionUpdate(
    EncryptedReactionUpdateDto Update,
    Guid OtherUserId);

public sealed class WhisperService(
    IDbContextFactory<InfernoDbContext> dbFactory,
    PresenceService presence,
    TimeProvider timeProvider,
    ILogger<WhisperService> logger,
    AttachmentService? attachments = null,
    InfernoLimits? limits = null)
{
    private readonly InfernoLimits _limits = limits ?? InfernoLimits.Default;

    public static readonly TimeSpan EditWindow = TimeSpan.FromHours(24);

    public async Task<IReadOnlyList<WhisperConversationDto>> GetConversationsAsync(
        Guid userId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var conversations = await db.DirectConversations
            .AsNoTracking()
            .Include(conversation => conversation.UserLow)
            .Include(conversation => conversation.UserHigh)
            .Where(conversation => conversation.UserLowId == userId || conversation.UserHighId == userId)
            .OrderByDescending(conversation => conversation.LastMessageAt)
            .ThenByDescending(conversation => conversation.CreatedAt)
            .ToListAsync(cancellationToken);

        var states = await db.ReadStates
            .AsNoTracking()
            .Where(state => state.UserId == userId && state.IsWhisper)
            .ToDictionaryAsync(state => state.TargetId, state => state.LastReadAt, cancellationToken);

        var missingStates = conversations
            .Where(conversation => !states.ContainsKey(conversation.Id))
            .ToArray();
        if (missingStates.Length > 0)
        {
            foreach (var conversation in missingStates)
            {
                // No read state means this user never opened the conversation.
                // Start at its creation, not at "now": otherwise the first
                // whisper from a new contact, received while offline, would be
                // marked as read just by loading the list.
                var baseline = conversation.CreatedAt;
                db.ReadStates.Add(new ReadState
                {
                    UserId = userId,
                    IsWhisper = true,
                    TargetId = conversation.Id,
                    LastReadAt = baseline
                });
                states[conversation.Id] = baseline;
            }
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Another device may have created the same baseline concurrently.
                db.ChangeTracker.Clear();
            }
        }

        var conversationIds = conversations.Select(conversation => conversation.Id).ToArray();
        var now = timeProvider.GetUtcNow();
        // Counted per conversation and only up to the cap: a long absence must
        // not make every list request walk the whole unread backlog. A
        // message whose time is up counts no more, also before the sweep
        // removes it.
        var unreadCounts = await db.ReadStates.AsNoTracking()
            .Where(state => state.UserId == userId &&
                            state.IsWhisper &&
                            conversationIds.Contains(state.TargetId))
            .Select(state => new
            {
                state.TargetId,
                Count = db.DirectMessages
                    .Where(message => message.ConversationId == state.TargetId &&
                                      message.SentAt > state.LastReadAt &&
                                      message.AuthorId != userId &&
                                      (message.ExpiresAt == null || message.ExpiresAt > now))
                    .Take(UnreadCounts.Cap)
                    .Count()
            })
            .ToDictionaryAsync(item => item.TargetId, item => item.Count, cancellationToken);

        var lastIds = conversations
            .Where(conversation => conversation.LastMessageId is not null)
            .Select(conversation => conversation.LastMessageId!.Value)
            .ToArray();
        var lastMessages = await db.DirectMessages.AsNoTracking()
            .Include(message => message.Author)
            .Include(message => message.Attachments)
            .Where(message => lastIds.Contains(message.Id))
            .ToDictionaryAsync(message => message.Id, cancellationToken);

        var result = new List<WhisperConversationDto>(conversations.Count);
        foreach (var conversation in conversations)
        {
            DateTimeOffset? lastRead = states.TryGetValue(conversation.Id, out var readAt)
                ? readAt
                : null;
            var unread = unreadCounts.GetValueOrDefault(conversation.Id);
            var summarized = conversation.LastMessageId is { } lastId && lastMessages.TryGetValue(lastId, out var found)
                ? found
                : null;
            var last = await PreviewAsync(db, conversation, summarized, now, cancellationToken);
            result.Add(ToDto(conversation, userId, last, lastRead, unread));
        }

        // A preview that had to fall back to an older message moves its
        // conversation down, as the sweep will.
        return result
            .OrderByDescending(conversation => conversation.LastMessageAt)
            .ThenByDescending(conversation => conversation.CreatedAt)
            .ToArray();
    }

    public async Task<(WhisperConversationDto Conversation, bool Created)> GetOrCreateAsync(
        Guid userId,
        Guid otherUserId,
        CancellationToken cancellationToken)
    {
        if (userId == otherUserId)
        {
            throw new ChatException("whisper_self", "You cannot whisper yourself.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var other = await db.Users.AsNoTracking().FirstOrDefaultAsync(user => user.Id == otherUserId, cancellationToken)
                    ?? throw new ChatException("user_not_found", "User not found.");
        if (other.BannedAt is not null)
        {
            throw new ChatException("user_not_found", "User not found.");
        }

        var (low, high) = OrderPair(userId, otherUserId);
        var existing = await db.DirectConversations
            .Include(conversation => conversation.UserLow)
            .Include(conversation => conversation.UserHigh)
            .FirstOrDefaultAsync(
                conversation => conversation.UserLowId == low && conversation.UserHighId == high,
                cancellationToken);

        if (existing is not null)
        {
            return (await ToDtoWithReadAsync(db, existing, userId, cancellationToken), false);
        }

        // A new conversation appears in the other member's list at once.
        await ChatService.EnsureNotMutedAsync(db, userId, timeProvider.GetUtcNow(), cancellationToken);

        var conversation = new DirectConversation
        {
            Id = Guid.NewGuid(),
            UserLowId = low,
            UserHighId = high,
            CreatedAt = timeProvider.GetUtcNow()
        };

        db.DirectConversations.Add(conversation);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Another device created the same unique user pair concurrently.
            db.ChangeTracker.Clear();
            var winner = await db.DirectConversations
                .Include(item => item.UserLow)
                .Include(item => item.UserHigh)
                .FirstOrDefaultAsync(
                    item => item.UserLowId == low && item.UserHighId == high,
                    cancellationToken);
            if (winner is null)
            {
                throw;
            }

            return (await ToDtoWithReadAsync(db, winner, userId, cancellationToken), false);
        }

        logger.LogInformation("Whisper conversation {ConversationId} created between {UserLow} and {UserHigh}.",
            conversation.Id, low, high);

        // Reload with the tracked navigation users for deterministic DTO mapping.
        var created = await db.DirectConversations
            .Include(item => item.UserLow)
            .Include(item => item.UserHigh)
            .FirstAsync(item => item.Id == conversation.Id, cancellationToken);

        return (await ToDtoWithReadAsync(db, created, userId, cancellationToken), true);
    }

    public async Task<WhisperConversationDto?> GetConversationAsync(
        Guid userId,
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var conversation = await db.DirectConversations
            .AsNoTracking()
            .Include(item => item.UserLow)
            .Include(item => item.UserHigh)
            .FirstOrDefaultAsync(
                item => item.Id == conversationId &&
                        (item.UserLowId == userId || item.UserHighId == userId),
                cancellationToken);
        return conversation is null
            ? null
            : await ToDtoWithReadAsync(db, conversation, userId, cancellationToken);
    }

    public Task<WhisperPageDto> GetMessagesAsync(
        Guid userId,
        Guid conversationId,
        DateTimeOffset? before,
        int limit,
        CancellationToken cancellationToken) =>
        GetMessagesAsync(userId, conversationId, before, null, limit, cancellationToken);

    /// <summary>
    /// One page of a conversation, newest last; the cursor works as in
    /// <see cref="ChatService.GetHistoryAsync(Guid, Guid, DateTimeOffset?, Guid?, int, CancellationToken)"/>.
    /// </summary>
    public async Task<WhisperPageDto> GetMessagesAsync(
        Guid userId,
        Guid conversationId,
        DateTimeOffset? before,
        Guid? beforeId,
        int limit,
        CancellationToken cancellationToken)
    {
        limit = Math.Clamp(limit, 1, _limits.MessagePageSize);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);

        if (!await IsParticipantAsync(db, userId, conversationId, cancellationToken))
        {
            throw new ChatException("whisper_not_found", "Conversation not found.");
        }

        var now = timeProvider.GetUtcNow();
        var query = db.DirectMessages
            .AsNoTracking()
            .Include(message => message.Author)
            .Include(message => message.Attachments)
            .Where(message => message.ConversationId == conversationId &&
                              (message.ExpiresAt == null || message.ExpiresAt > now));

        if (before is { } cutoff)
        {
            query = beforeId is { } cutoffId
                ? query.Where(message => message.SentAt < cutoff ||
                                         (message.SentAt == cutoff && message.Id.CompareTo(cutoffId) < 0))
                : query.Where(message => message.SentAt < cutoff);
        }

        var page = await query
            .OrderByDescending(message => message.SentAt)
            .ThenByDescending(message => message.Id)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);

        var hasMore = page.Count > limit;
        if (hasMore)
        {
            page.RemoveAt(page.Count - 1);
        }

        page.Reverse();
        var reactions = await ReactionStore.LoadManyAsync(
            db,
            page.Select(message => message.Id).ToArray(),
            true,
            userId,
            cancellationToken);
        var encryptedReactions = await ReactionStore.LoadEncryptedManyAsync(
            db,
            page.Select(message => message.Id).ToArray(),
            true,
            cancellationToken);

        return new WhisperPageDto(
            page.Select(message => DtoMapper.ToWhisperMessage(
                message,
                reactions.GetValueOrDefault(message.Id),
                encryptedReactions.GetValueOrDefault(message.Id))).ToArray(),
            hasMore);
    }

    /// <summary>
    /// The page right after a cursor, oldest first; see
    /// <see cref="ChatService.GetNewerAsync"/>.
    /// </summary>
    public async Task<WhisperPageDto> GetNewerAsync(
        Guid userId,
        Guid conversationId,
        DateTimeOffset after,
        Guid? afterId,
        int limit,
        CancellationToken cancellationToken)
    {
        limit = Math.Clamp(limit, 1, _limits.MessagePageSize);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);

        if (!await IsParticipantAsync(db, userId, conversationId, cancellationToken))
        {
            throw new ChatException("whisper_not_found", "Conversation not found.");
        }

        var now = timeProvider.GetUtcNow();
        var query = db.DirectMessages
            .AsNoTracking()
            .Include(message => message.Author)
            .Include(message => message.Attachments)
            .Where(message => message.ConversationId == conversationId &&
                              (message.ExpiresAt == null || message.ExpiresAt > now));
        query = afterId is { } cursorId
            ? query.Where(message => message.SentAt > after ||
                                     (message.SentAt == after && message.Id.CompareTo(cursorId) > 0))
            : query.Where(message => message.SentAt > after);

        var page = await query
            .OrderBy(message => message.SentAt)
            .ThenBy(message => message.Id)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);

        var hasMore = page.Count > limit;
        if (hasMore)
        {
            page.RemoveAt(page.Count - 1);
        }

        var reactions = await ReactionStore.LoadManyAsync(
            db,
            page.Select(message => message.Id).ToArray(),
            true,
            userId,
            cancellationToken);
        var encryptedReactions = await ReactionStore.LoadEncryptedManyAsync(
            db,
            page.Select(message => message.Id).ToArray(),
            true,
            cancellationToken);

        return new WhisperPageDto(
            page.Select(message => DtoMapper.ToWhisperMessage(
                message,
                reactions.GetValueOrDefault(message.Id),
                encryptedReactions.GetValueOrDefault(message.Id))).ToArray(),
            hasMore);
    }

    /// <summary>Sends one whisper: its envelope, nothing readable (tests and tools).</summary>
    public Task<WhisperDelivery> SendEnvelopeAsync(
        Guid userId,
        Guid conversationId,
        string encryptedContent,
        string? clientNonce,
        CancellationToken cancellationToken,
        Guid? attachmentId = null) =>
        SendWithAttachmentsAsync(
            userId,
            conversationId,
            null,
            clientNonce,
            attachmentId is null ? null : [attachmentId.Value],
            encryptedContent,
            null,
            cancellationToken);

    public async Task<WhisperDelivery> SendWithAttachmentsAsync(
        Guid userId,
        Guid conversationId,
        string? rawContent,
        string? clientNonce,
        IReadOnlyList<Guid>? attachmentIds,
        string? encryptedContent,
        Guid? replyToMessageId,
        CancellationToken cancellationToken)
    {
        // Whispers are end-to-end encrypted without exception.
        if (string.IsNullOrWhiteSpace(encryptedContent))
        {
            throw new ChatException("encryption_required", "Whispers are end-to-end encrypted.");
        }

        if (ChatText.Normalize(rawContent).Length != 0)
        {
            throw new ChatException("encrypted_content_conflict", "Encrypted messages cannot contain plaintext.");
        }

        if (encryptedContent.Length > Inferno.Shared.Crypto.E2eeCrypto.MaxEnvelopeLength)
        {
            throw new ChatException("encrypted_content_too_large", "The encrypted message is too large.");
        }

        ChatService.EnsureEnvelopeOf(userId, encryptedContent);
        attachmentIds = NormalizeAttachmentIds(attachmentIds, _limits);

        // A blank nonce is no nonce. Stored as-is it would match the unique
        // (author, nonce) index, and every later message with a blank nonce
        // would be answered with the first one instead of being sent.
        if (string.IsNullOrWhiteSpace(clientNonce) || clientNonce.Length > 64)
        {
            clientNonce = null;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var conversation = await LoadConversationAsync(db, userId, conversationId, cancellationToken)
                           ?? throw new ChatException("whisper_not_found", "Conversation not found.");

        var authorId = userId;
        var author = conversation.UserLowId == authorId ? conversation.UserLow : conversation.UserHigh;
        EnsureCanCommunicate(author);

        if (replyToMessageId is { } replyId &&
            !await db.DirectMessages.AsNoTracking().AnyAsync(
                item => item.Id == replyId && item.ConversationId == conversationId,
                cancellationToken))
        {
            throw new ChatException("reply_not_found", "The referenced message is not available in this conversation.");
        }

        if (clientNonce is not null)
        {
            var existing = await db.DirectMessages
                .Include(message => message.Author)
                .Include(message => message.Attachments)
                .FirstOrDefaultAsync(
                    message => message.AuthorId == authorId && message.ClientNonce == clientNonce,
                    cancellationToken);
            if (existing is not null)
            {
                if (existing.ConversationId != conversationId)
                {
                    throw new ChatException("nonce_conflict", "Invalid client nonce.");
                }

                return new WhisperDelivery(
                    DtoMapper.ToWhisperMessage(existing),
                    OtherUserId(conversation, authorId));
            }
        }

        // The conversation's timer decides when the whisper disappears, not
        // the sender: what an app says about it is inside the envelope.
        var sentAt = timeProvider.GetUtcNow();
        var message = new DirectMessage
        {
            Id = Guid.NewGuid(),
            ConversationId = conversationId,
            AuthorId = authorId,
            Author = author,
            EncryptedContent = encryptedContent,
            ClientNonce = clientNonce,
            ReplyToMessageId = replyToMessageId,
            SentAt = sentAt,
            ExpiresAt = InfernoDisappearing.ExpiresAt(sentAt, conversation.TimerSeconds),
            SenderKeyId = ChatService.SenderKeyOf(encryptedContent)
        };

        if (attachmentIds is { Count: > 0 })
        {
            if (attachments is null)
            {
                throw new ChatException("attachment_unavailable", "Attachments are not available.");
            }

            foreach (var attachmentId in attachmentIds)
            {
                var attachment = await attachments.ClaimAsync(
                    db, userId, attachmentId, null, message.Id, cancellationToken);
                message.Attachments.Add(attachment);
            }
        }

        db.DirectMessages.Add(message);
        try
        {
            await SaveWithSummaryAsync(db, conversationId, sentAt, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            throw new ChatException("attachment_not_found", "An attachment was already claimed by another message.");
        }
        catch (DbUpdateException) when (clientNonce is not null)
        {
            db.ChangeTracker.Clear();
            var winner = await db.DirectMessages.AsNoTracking()
                .Include(item => item.Author)
                .Include(item => item.Attachments)
                .FirstOrDefaultAsync(
                    item => item.AuthorId == authorId && item.ClientNonce == clientNonce,
                    cancellationToken);
            if (winner is null)
            {
                throw;
            }

            if (winner.ConversationId != conversationId)
            {
                throw new ChatException("nonce_conflict", "Invalid client nonce.");
            }

            return new WhisperDelivery(
                DtoMapper.ToWhisperMessage(winner),
                OtherUserId(conversation, authorId));
        }

        return new WhisperDelivery(
            DtoMapper.ToWhisperMessage(message),
            OtherUserId(conversation, authorId));
    }

    /// <summary>
    /// A participant's reaction to a whisper, as an envelope (or null to
    /// take it back). The server learns that the participant reacted, not
    /// with what.
    /// </summary>
    public async Task<WhisperEncryptedReactionUpdate> SetEncryptedReactionAsync(
        Guid userId,
        Guid messageId,
        string? encryptedContent,
        CancellationToken cancellationToken)
    {
        ReactionStore.EnsureReactionEnvelope(userId, encryptedContent);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var target = await db.DirectMessages.AsNoTracking()
            .Where(message => message.Id == messageId && (message.ExpiresAt == null || message.ExpiresAt > now))
            .Select(message => new { message.ConversationId })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new ChatException("message_not_found", "Message not found.");
        var conversation = await LoadConversationAsync(db, userId, target.ConversationId, cancellationToken)
            ?? throw new ChatException("whisper_not_found", "Conversation not found.");
        await ChatService.EnsureNotMutedAsync(db, userId, now, cancellationToken);
        var stored = await ReactionStore.SetEncryptedAsync(db, messageId, true, userId, encryptedContent, now, cancellationToken);
        return new WhisperEncryptedReactionUpdate(
            new EncryptedReactionUpdateDto(messageId, true, target.ConversationId, userId, encryptedContent, stored),
            OtherUserId(conversation, userId));
    }

    /// <summary>
    /// Replaces a whisper's envelope with a new one from its author: an
    /// edit. The server can read neither; both apps check that the new one
    /// is signed by the same account, made for the same message (nonce and
    /// send time) and newer than the one they show.
    /// </summary>
    public async Task<WhisperDelivery> EditAsync(
        Guid userId,
        Guid messageId,
        string? encryptedContent,
        CancellationToken cancellationToken)
    {
        ChatService.EnsureEditEnvelope(userId, encryptedContent);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var message = await db.DirectMessages
            .Include(item => item.Author)
            .Include(item => item.Attachments)
            .Include(item => item.Conversation)
            .FirstOrDefaultAsync(item => item.Id == messageId, cancellationToken);
        if (message is null ||
            (message.Conversation.UserLowId != userId && message.Conversation.UserHighId != userId) ||
            message.ExpiresAt <= timeProvider.GetUtcNow())
        {
            throw new ChatException("message_not_found", "Message not found.");
        }

        if (message.AuthorId != userId)
        {
            throw new ChatException("forbidden", "Only the author can edit a whisper.");
        }

        EnsureCanCommunicate(message.Author);
        if (timeProvider.GetUtcNow() - message.SentAt > ChatService.EditWindow)
        {
            throw new ChatException("edit_window_expired", "This message can no longer be edited.");
        }

        message.EncryptedContent = encryptedContent!;
        // The edit may be written under a newer key; when the whisper
        // disappears does not change.
        message.SenderKeyId = ChatService.SenderKeyOf(encryptedContent);
        message.EditedAt = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return new WhisperDelivery(DtoMapper.ToWhisperMessage(message), OtherUserId(message.Conversation, userId));
    }

    public async Task<(Guid ConversationId, Guid MessageId, Guid OtherUserId)> DeleteAsync(
        Guid userId,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var message = await db.DirectMessages
            .Include(item => item.Attachments)
            .Include(item => item.Conversation)
            .ThenInclude(conversation => conversation.UserLow)
            .Include(item => item.Conversation)
            .ThenInclude(conversation => conversation.UserHigh)
            .FirstOrDefaultAsync(item => item.Id == messageId, cancellationToken)
            ?? throw new ChatException("message_not_found", "Message not found.");

        var conversation = message.Conversation;
        if (conversation.UserLowId != userId && conversation.UserHighId != userId)
        {
            throw new ChatException("forbidden", "You cannot delete this message.");
        }

        var actor = conversation.UserLowId == userId ? conversation.UserLow : conversation.UserHigh;
        if (actor.BannedAt is not null)
        {
            throw new ChatException("banned", "This account is banned.");
        }

        // Same hierarchy as in rooms: a moderator may remove a member's
        // message, but not one of another moderator or an administrator.
        var author = message.AuthorId == conversation.UserLowId ? conversation.UserLow : conversation.UserHigh;
        if (message.AuthorId != userId && !ChatService.CanModerateAuthor(actor.Role, author.Role))
        {
            throw new ChatException("forbidden", "You cannot delete this message.");
        }

        var otherUserId = OtherUserId(conversation, userId);
        var storedFiles = message.Attachments.Select(item => item.StorageName).ToArray();
        db.DirectMessages.Remove(message);
        await SaveWithSummaryAsync(
            db,
            conversation.Id,
            timeProvider.GetUtcNow(),
            cancellationToken,
            () => ReactionStore.DeleteForMessageAsync(db, message.Id, true, cancellationToken));
        attachments?.DeleteStoredFiles(storedFiles);
        return (conversation.Id, message.Id, otherUserId);
    }

    /// <summary>
    /// Stores the disappearing-message timer a participant set and signed
    /// (<see cref="DisappearingTimers.Accept"/>), and keeps the change in the
    /// conversation's history in the same transaction. Messages sent from
    /// now on disappear that long after they were sent; those sent before
    /// keep their time. Returns the change and both participants, whose
    /// devices are told.
    /// </summary>
    public async Task<DisappearingTimerChange> SetTimerAsync(
        Guid userId,
        Guid conversationId,
        DisappearingTimerDto? timer,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var conversation = await db.DirectConversations.AsNoTracking()
            .Where(item => item.Id == conversationId &&
                           (item.UserLowId == userId || item.UserHighId == userId))
            .Select(item => new { item.UserLowId, item.UserHighId, item.TimerSetAt })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new ChatException("whisper_not_found", "Conversation not found.", StatusCodes.Status404NotFound);

        // Both participants see the change in the conversation.
        var now = timeProvider.GetUtcNow();
        await ChatService.EnsureNotMutedAsync(db, userId, now, cancellationToken);
        var identityKey = await db.Users.AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => user.IdentityPublicKey)
            .FirstOrDefaultAsync(cancellationToken);
        var accepted = DisappearingTimers.Accept(timer, userId, identityKey, conversationId, isWhisper: true, conversation.TimerSetAt, now);

        // Only over an earlier setting, also when two arrive at once.
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            var stored = await db.DirectConversations
                .Where(item => item.Id == conversationId &&
                               (item.TimerSetAt == null || item.TimerSetAt < accepted.SetAt))
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(item => item.TimerSeconds, accepted.Seconds)
                        .SetProperty(item => item.TimerSetBy, (Guid?)userId)
                        .SetProperty(item => item.TimerSetAt, (DateTimeOffset?)accepted.SetAt)
                        .SetProperty(item => item.TimerSignature, accepted.Signature),
                    cancellationToken);
            if (stored == 0)
            {
                throw DisappearingTimers.Outdated();
            }

            db.TimerChanges.Add(DisappearingTimers.Record(accepted, directConversationId: conversationId));
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        logger.LogInformation(
            "Disappearing-message timer of whisper conversation {ConversationId} set to {Seconds} s by {UserId}.",
            conversationId,
            accepted.Seconds,
            userId);
        return new DisappearingTimerChange(
            new DisappearingTimerChangedDto(conversationId, true, accepted),
            [conversation.UserLowId, conversation.UserHighId]);
    }

    /// <summary>
    /// The newest changes of the conversation's timer, oldest first
    /// (<see cref="DisappearingTimers.LoadChangesAsync"/>); like its
    /// messages, only for its participants.
    /// </summary>
    public async Task<IReadOnlyList<DisappearingTimerChangeDto>> GetTimerChangesAsync(
        Guid userId,
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (!await IsParticipantAsync(db, userId, conversationId, cancellationToken))
        {
            throw new ChatException("whisper_not_found", "Conversation not found.", StatusCodes.Status404NotFound);
        }

        return await DisappearingTimers.LoadChangesAsync(
            db,
            db.TimerChanges.Where(change => change.DirectConversationId == conversationId),
            cancellationToken);
    }

    public async Task<Guid?> GetOtherUserIdAsync(
        Guid userId,
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var conversation = await db.DirectConversations
            .AsNoTracking()
            .FirstOrDefaultAsync(
                item => item.Id == conversationId &&
                        (item.UserLowId == userId || item.UserHighId == userId),
                cancellationToken);

        return conversation is null ? null : OtherUserId(conversation, userId);
    }

    private async Task<DirectConversation?> LoadConversationAsync(
        InfernoDbContext db,
        Guid userId,
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        return await db.DirectConversations
            .Include(conversation => conversation.UserLow)
            .Include(conversation => conversation.UserHigh)
            .FirstOrDefaultAsync(
                conversation => conversation.Id == conversationId &&
                                (conversation.UserLowId == userId || conversation.UserHighId == userId),
                cancellationToken);
    }

    private static async Task<bool> IsParticipantAsync(
        InfernoDbContext db,
        Guid userId,
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        return await db.DirectConversations.AnyAsync(
            conversation => conversation.Id == conversationId &&
                            (conversation.UserLowId == userId || conversation.UserHighId == userId),
            cancellationToken);
    }

    private void EnsureCanCommunicate(User author)
    {
        if (author.BannedAt is not null)
        {
            throw new ChatException("banned", "This account is banned.");
        }

        if (author.MutedUntil > timeProvider.GetUtcNow())
        {
            throw new ChatException("muted", "You are muted by a moderator.");
        }
    }

    /// <summary>
    /// Saves pending changes of a conversation and rewrites its summary
    /// (preview, time, newest message) from the newest message in the same
    /// write transaction. SQLite runs one write transaction at a time, so the
    /// summary always describes the newest message, also when sends, edits,
    /// deletions and the retention overlap; copying values loaded before the
    /// write could leave an older message in the list.
    /// </summary>
    private static async Task SaveWithSummaryAsync(
        InfernoDbContext db,
        Guid conversationId,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        Func<Task>? beforeSave = null)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (beforeSave is not null)
        {
            await beforeSave();
        }

        await db.SaveChangesAsync(cancellationToken);
        await RefreshSummaryAsync(db, conversationId, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Points the conversation summary at its newest message whose time is
    /// not up at <paramref name="now"/>, or clears it when the conversation
    /// has no such message left. Call it inside a write transaction, so no
    /// other write lands between reading the newest message and storing the
    /// summary.
    /// </summary>
    internal static async Task RefreshSummaryAsync(
        InfernoDbContext db,
        Guid conversationId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var newest = await db.DirectMessages.AsNoTracking()
            .Where(message => message.ConversationId == conversationId &&
                              (message.ExpiresAt == null || message.ExpiresAt > now))
            .OrderByDescending(message => message.SentAt)
            .ThenByDescending(message => message.Id)
            .Select(message => new { message.Id, message.SentAt })
            .FirstOrDefaultAsync(cancellationToken);

        Guid? lastId = newest?.Id;
        DateTimeOffset? lastAt = newest?.SentAt;
        await db.DirectConversations
            .Where(conversation => conversation.Id == conversationId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(conversation => conversation.LastMessageId, lastId)
                    .SetProperty(conversation => conversation.LastMessageAt, lastAt),
                cancellationToken);
    }

    private async Task<WhisperConversationDto> ToDtoWithReadAsync(
        InfernoDbContext db,
        DirectConversation conversation,
        Guid userId,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var state = await db.ReadStates.AsNoTracking().FirstOrDefaultAsync(
            item => item.UserId == userId &&
                    item.IsWhisper &&
                    item.TargetId == conversation.Id,
            cancellationToken);
        var lastRead = state?.LastReadAt;
        var unreadMessages = db.DirectMessages.Where(
            message => message.ConversationId == conversation.Id &&
                       message.AuthorId != userId &&
                       (message.ExpiresAt == null || message.ExpiresAt > now));
        if (lastRead is { } readAt)
        {
            unreadMessages = unreadMessages.Where(message => message.SentAt > readAt);
        }

        var unread = await unreadMessages.Take(UnreadCounts.Cap).CountAsync(cancellationToken);
        var summarized = conversation.LastMessageId is { } lastId
            ? await db.DirectMessages.AsNoTracking()
                .Include(message => message.Author)
                .Include(message => message.Attachments)
                .FirstOrDefaultAsync(message => message.Id == lastId, cancellationToken)
            : null;
        var last = await PreviewAsync(db, conversation, summarized, now, cancellationToken);
        return ToDto(conversation, userId, last, lastRead, unread);
    }

    /// <summary>
    /// The message a conversation's preview shows: its newest one, never one
    /// whose time is up. The summary points at the newest message; between
    /// that message's expiry and the sweep that removes it (and after a
    /// deletion the summary has not caught up with) the newest message still
    /// there is looked up instead.
    /// </summary>
    private static async Task<DirectMessage?> PreviewAsync(
        InfernoDbContext db,
        DirectConversation conversation,
        DirectMessage? summarized,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (conversation.LastMessageId is null)
        {
            return null;
        }

        if (summarized is not null && !(summarized.ExpiresAt <= now))
        {
            return summarized;
        }

        return await db.DirectMessages.AsNoTracking()
            .Include(message => message.Author)
            .Include(message => message.Attachments)
            .Where(message => message.ConversationId == conversation.Id &&
                              (message.ExpiresAt == null || message.ExpiresAt > now))
            .OrderByDescending(message => message.SentAt)
            .ThenByDescending(message => message.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private WhisperConversationDto ToDto(
        DirectConversation conversation,
        Guid userId,
        DirectMessage? lastMessage,
        DateTimeOffset? lastReadAt = null,
        int unreadCount = 0)
    {
        var other = conversation.UserLowId == userId ? conversation.UserHigh : conversation.UserLow;
        return new WhisperConversationDto(
            conversation.Id,
            DtoMapper.ToUserSummary(other, presence.IsOnline(other.Id)),
            lastMessage is null ? null : DtoMapper.ToWhisperMessage(lastMessage),
            lastMessage?.SentAt,
            conversation.CreatedAt,
            lastReadAt,
            unreadCount,
            DtoMapper.ToTimerDto(conversation));
    }

    private static IReadOnlyList<Guid>? NormalizeAttachmentIds(
        IReadOnlyList<Guid>? attachmentIds,
        InfernoLimits limits)
    {
        if (attachmentIds is null || attachmentIds.Count == 0)
        {
            return null;
        }

        var distinct = attachmentIds.Where(id => id != Guid.Empty).Distinct().ToArray();
        if (distinct.Length == 0)
        {
            return null;
        }

        if (distinct.Length > limits.MaxAttachmentsPerMessage)
        {
            throw new ChatException(
                "attachment_limit",
                $"A message can contain at most {limits.MaxAttachmentsPerMessage} attachments.");
        }

        return distinct;
    }

    private static Guid OtherUserId(DirectConversation conversation, Guid userId) =>
        conversation.UserLowId == userId ? conversation.UserHighId : conversation.UserLowId;

    private static (Guid Low, Guid High) OrderPair(Guid first, Guid second) =>
        first.CompareTo(second) <= 0 ? (first, second) : (second, first);

}

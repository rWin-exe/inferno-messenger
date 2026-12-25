using Microsoft.EntityFrameworkCore;
using Inferno.Server.Auth;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Validation;

namespace Inferno.Server.Services;

/// <summary>
/// A request the domain rules refuse. <see cref="Code"/> is the stable error
/// code clients localize; most refusals are 400, some (overload, rate
/// limits) carry their own status.
/// </summary>
public sealed class ChatException(string code, string message, int statusCode = StatusCodes.Status400BadRequest)
    : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}

public sealed record ChannelMessageDelivery(MessageDto Message, ChannelAudience Audience);

public sealed record ChannelMessageDeletion(Guid ChannelId, Guid MessageId, ChannelAudience Audience);

public sealed record ChannelEncryptedReactionUpdate(
    EncryptedReactionUpdateDto Update,
    ChannelAudience Audience);

public sealed record ChannelReactionUpdate(
    Guid ChannelId,
    Guid MessageId,
    IReadOnlyList<ReactionDto> Reactions,
    ChannelAudience Audience);

public sealed class ChatService(
    IDbContextFactory<InfernoDbContext> dbFactory,
    TimeProvider timeProvider,
    ILogger<ChatService> logger,
    AttachmentService? attachments = null,
    InfernoLimits? limits = null,
    SearchGate? searchGate = null)
{
    private readonly InfernoLimits _limits = limits ?? InfernoLimits.Default;
    private readonly SearchGate _searchGate = searchGate ?? new SearchGate();

    public static readonly TimeSpan EditWindow = TimeSpan.FromHours(24);

    public Task<MessagePageDto> GetHistoryAsync(
        Guid userId,
        Guid channelId,
        DateTimeOffset? before,
        int limit,
        CancellationToken cancellationToken) =>
        GetHistoryAsync(userId, channelId, before, null, limit, cancellationToken);

    /// <summary>
    /// One page of history, newest last. The cursor is the oldest message the
    /// client holds: its send time and, from clients that send it, its id.
    /// With the send time alone, a second message stored in the same tick as
    /// the cursor fell between two pages and was never shown.
    /// </summary>
    public async Task<MessagePageDto> GetHistoryAsync(
        Guid userId,
        Guid channelId,
        DateTimeOffset? before,
        Guid? beforeId,
        int limit,
        CancellationToken cancellationToken)
    {
        limit = Math.Clamp(limit, 1, _limits.MessagePageSize);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var historyStart = await EnsureChannelAccessAsync(db, userId, channelId, cancellationToken);

        var now = timeProvider.GetUtcNow();
        var query = db.Messages
            .AsNoTracking()
            .Include(x => x.Author)
            .Include(x => x.Attachments)
            .Where(x => x.ChannelId == channelId && (x.ExpiresAt == null || x.ExpiresAt > now));
        if (historyStart is { } start)
        {
            query = query.Where(x => x.SentAt >= start);
        }

        if (before is { } cutoff)
        {
            query = beforeId is { } cutoffId
                ? query.Where(x => x.SentAt < cutoff || (x.SentAt == cutoff && x.Id.CompareTo(cutoffId) < 0))
                : query.Where(x => x.SentAt < cutoff);
        }

        var page = await query
            .OrderByDescending(x => x.SentAt)
            .ThenByDescending(x => x.Id)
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
            false,
            userId,
            cancellationToken);
        var encryptedReactions = await ReactionStore.LoadEncryptedManyAsync(
            db,
            page.Select(message => message.Id).ToArray(),
            false,
            cancellationToken);

        return new MessagePageDto(
            page.Select(message => DtoMapper.ToMessageDto(
                message,
                reactions.GetValueOrDefault(message.Id),
                encryptedReactions.GetValueOrDefault(message.Id))).ToArray(),
            hasMore);
    }

    /// <summary>
    /// The page of messages right after a cursor (send time and id), oldest
    /// first: for a client that shows an older part of the history (after
    /// jumping to a search hit) and reads on towards the present.
    /// <see cref="MessagePageDto.HasMore"/> says whether newer ones follow.
    /// </summary>
    public async Task<MessagePageDto> GetNewerAsync(
        Guid userId,
        Guid channelId,
        DateTimeOffset after,
        Guid? afterId,
        int limit,
        CancellationToken cancellationToken)
    {
        limit = Math.Clamp(limit, 1, _limits.MessagePageSize);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var historyStart = await EnsureChannelAccessAsync(db, userId, channelId, cancellationToken);

        var now = timeProvider.GetUtcNow();
        var query = db.Messages
            .AsNoTracking()
            .Include(x => x.Author)
            .Include(x => x.Attachments)
            .Where(x => x.ChannelId == channelId && (x.ExpiresAt == null || x.ExpiresAt > now));
        if (historyStart is { } start)
        {
            query = query.Where(x => x.SentAt >= start);
        }

        query = afterId is { } cursorId
            ? query.Where(x => x.SentAt > after || (x.SentAt == after && x.Id.CompareTo(cursorId) > 0))
            : query.Where(x => x.SentAt > after);

        var page = await query
            .OrderBy(x => x.SentAt)
            .ThenBy(x => x.Id)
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
            false,
            userId,
            cancellationToken);
        var encryptedReactions = await ReactionStore.LoadEncryptedManyAsync(
            db,
            page.Select(message => message.Id).ToArray(),
            false,
            cancellationToken);

        return new MessagePageDto(
            page.Select(message => DtoMapper.ToMessageDto(
                message,
                reactions.GetValueOrDefault(message.Id),
                encryptedReactions.GetValueOrDefault(message.Id))).ToArray(),
            hasMore);
    }

    public Task<ChannelMessageDelivery> SendAsync(
        Guid authorId,
        Guid channelId,
        string? rawContent,
        string? clientNonce,
        CancellationToken cancellationToken) =>
        SendAsync(authorId, channelId, rawContent, clientNonce, null, cancellationToken);

    public Task<ChannelMessageDelivery> SendAsync(
        Guid authorId,
        Guid channelId,
        string? rawContent,
        string? clientNonce,
        Guid? attachmentId,
        CancellationToken cancellationToken) =>
        SendAsync(authorId, channelId, rawContent, clientNonce, attachmentId, null, cancellationToken);

    public async Task<IReadOnlyList<MessageDto>> SearchAsync(
        Guid userId,
        Guid channelId,
        string? rawQuery,
        int limit,
        CancellationToken cancellationToken)
    {
        var query = ChatText.NormalizeSingleLine(rawQuery);
        if (query.Length is < 2 or > 100)
        {
            throw new ChatException("search_invalid", "The search query must contain 2-100 characters.");
        }

        limit = Math.Clamp(limit, 1, 50);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await EnsureChannelAccessAsync(db, userId, channelId, cancellationToken);
        if ((await BuildAudienceAsync(db, channelId, cancellationToken)).IsPrivate)
        {
            // The server holds only envelopes there; the app searches on the device.
            throw new ChatException("search_encrypted", "Encrypted conversations are searched on the device.");
        }

        using var slot = await _searchGate.EnterAsync(userId, cancellationToken);
        var lowered = query.ToLowerInvariant();
        var messages = await db.Messages
            .AsNoTracking()
            .Include(message => message.Author)
            .Include(message => message.Attachments)
            .Where(message => message.ChannelId == channelId &&
                              InfernoDbFunctions.UnicodeLower(message.Content).Contains(lowered))
            .OrderByDescending(message => message.SentAt)
            .ThenByDescending(message => message.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);
        var reactions = await ReactionStore.LoadManyAsync(
            db,
            messages.Select(message => message.Id).ToArray(),
            false,
            userId,
            cancellationToken);
        var encryptedReactions = await ReactionStore.LoadEncryptedManyAsync(
            db,
            messages.Select(message => message.Id).ToArray(),
            false,
            cancellationToken);
        return messages
            .Select(message => DtoMapper.ToMessageDto(
                message,
                reactions.GetValueOrDefault(message.Id),
                encryptedReactions.GetValueOrDefault(message.Id)))
            .ToArray();
    }

    public Task<ChannelMessageDelivery> SendAsync(
        Guid authorId,
        Guid channelId,
        string? rawContent,
        string? clientNonce,
        Guid? attachmentId,
        string? encryptedContent,
        CancellationToken cancellationToken) =>
        SendWithAttachmentsAsync(
            authorId,
            channelId,
            rawContent,
            clientNonce,
            attachmentId is null ? null : [attachmentId.Value],
            encryptedContent,
            null,
            cancellationToken);

    public async Task<ChannelMessageDelivery> SendWithAttachmentsAsync(
        Guid authorId,
        Guid channelId,
        string? rawContent,
        string? clientNonce,
        IReadOnlyList<Guid>? attachmentIds,
        string? encryptedContent,
        Guid? replyToMessageId,
        CancellationToken cancellationToken)
    {
        var content = ChatText.Normalize(rawContent);
        var isEncrypted = !string.IsNullOrWhiteSpace(encryptedContent);
        attachmentIds = NormalizeAttachmentIds(attachmentIds, _limits);
        if (isEncrypted)
        {
            if (content.Length != 0)
            {
                throw new ChatException("encrypted_content_conflict", "Encrypted messages cannot contain plaintext.");
            }

            if (encryptedContent!.Length > Inferno.Shared.Crypto.E2eeCrypto.MaxEnvelopeLength)
            {
                throw new ChatException("encrypted_content_too_large", "The encrypted message is too large.");
            }

            EnsureEnvelopeOf(authorId, encryptedContent);
        }
        else if (!ChatText.IsValidMessage(content, _limits) &&
                 !(attachmentIds is { Count: > 0 } && content.Length == 0))
        {
            throw new ChatException("message_invalid", "The message is empty or too long.");
        }

        // A blank nonce is no nonce. Stored as-is it would match the unique
        // (author, nonce) index, and every later message with a blank nonce
        // would be answered with the first one instead of being sent.
        if (string.IsNullOrWhiteSpace(clientNonce) || clientNonce.Length > 64)
        {
            clientNonce = null;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var author = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == authorId, cancellationToken)
                     ?? throw new ChatException("unauthorized", "Unknown user.");
        if (author.BannedAt is not null)
        {
            throw new ChatException("banned", "This account is banned.");
        }

        if (author.MutedUntil > timeProvider.GetUtcNow())
        {
            throw new ChatException("muted", "You are muted by a moderator.");
        }

        await EnsureChannelAccessAsync(db, authorId, channelId, cancellationToken);
        var audience = await BuildAudienceAsync(db, channelId, cancellationToken);
        // Private rooms are end-to-end encrypted without exception; public
        // rooms never are (every member of the server reads them).
        if (audience.IsPrivate && !isEncrypted)
        {
            throw new ChatException("encryption_required", "Messages in private rooms are end-to-end encrypted.");
        }

        if (!audience.IsPrivate && isEncrypted)
        {
            throw new ChatException("e2ee_public_room_unsupported", "Messages in public rooms are not end-to-end encrypted.");
        }

        if (replyToMessageId is { } replyId &&
            !await db.Messages.AsNoTracking().AnyAsync(
                item => item.Id == replyId && item.ChannelId == channelId,
                cancellationToken))
        {
            throw new ChatException("reply_not_found", "The referenced message is not available in this room.");
        }

        if (clientNonce is not null)
        {
            var existing = await db.Messages
                .AsNoTracking()
                .Include(x => x.Author)
                .Include(x => x.Attachments)
                .FirstOrDefaultAsync(
                    x => x.AuthorId == authorId && x.ClientNonce == clientNonce,
                    cancellationToken);
            if (existing is not null)
            {
                if (existing.ChannelId != channelId)
                {
                    throw new ChatException("nonce_conflict", "Invalid client nonce.");
                }

                return new ChannelMessageDelivery(
                    DtoMapper.ToMessageDto(existing) with { ClientNonce = clientNonce },
                    audience);
            }
        }

        // A private room's timer decides when the message disappears, not
        // the sender: what an app says about it is inside the envelope.
        var timerSeconds = audience.IsPrivate
            ? await db.Channels.AsNoTracking()
                .Where(channel => channel.Id == channelId)
                .Select(channel => channel.TimerSeconds)
                .FirstOrDefaultAsync(cancellationToken)
            : InfernoDisappearing.Off;
        var sentAt = timeProvider.GetUtcNow();
        var message = new Message
        {
            Id = Guid.NewGuid(),
            ChannelId = channelId,
            AuthorId = authorId,
            Content = content,
            EncryptedContent = isEncrypted ? encryptedContent : null,
            ClientNonce = clientNonce,
            ReplyToMessageId = replyToMessageId,
            SentAt = sentAt,
            ExpiresAt = InfernoDisappearing.ExpiresAt(sentAt, timerSeconds),
            SenderKeyId = isEncrypted ? SenderKeyOf(encryptedContent) : null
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
                    db, authorId, attachmentId, message.Id, null, cancellationToken);
                message.Attachments.Add(attachment);
            }
        }

        db.Messages.Add(message);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            throw new ChatException("attachment_not_found", "An attachment was already claimed by another message.");
        }
        catch (DbUpdateException) when (clientNonce is not null)
        {
            // The unique (AuthorId, ClientNonce) index won by a concurrent
            // retry. Return that canonical message instead of surfacing 500.
            db.ChangeTracker.Clear();
            var winner = await db.Messages.AsNoTracking()
                .Include(item => item.Author)
                .Include(item => item.Attachments)
                .FirstOrDefaultAsync(
                    item => item.AuthorId == authorId && item.ClientNonce == clientNonce,
                    cancellationToken);
            if (winner is null)
            {
                throw;
            }

            if (winner.ChannelId != channelId)
            {
                throw new ChatException("nonce_conflict", "Invalid client nonce.");
            }

            return new ChannelMessageDelivery(
                DtoMapper.ToMessageDto(winner) with { ClientNonce = clientNonce },
                audience);
        }
        logger.LogDebug("Message {MessageId} stored in channel {ChannelId}.", message.Id, channelId);

        return new ChannelMessageDelivery(
            new MessageDto(
                message.Id,
                message.ChannelId,
                message.AuthorId,
                author.DisplayName,
                author.Accent,
                author.Role,
                message.Content,
                message.SentAt,
                null,
                clientNonce,
                message.Attachments.Select(DtoMapper.ToAttachmentDto).ToArray(),
                message.EncryptedContent,
                message.ReplyToMessageId,
                ExpiresAt: message.ExpiresAt),
            audience);
    }

    public async Task<ChannelReactionUpdate> ToggleReactionAsync(
        Guid userId,
        Guid messageId,
        string? rawEmoji,
        CancellationToken cancellationToken)
    {
        var emoji = ReactionStore.NormalizeEmoji(rawEmoji);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var target = await db.Messages.AsNoTracking()
            .Where(message => message.Id == messageId)
            .Select(message => new { message.ChannelId })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new ChatException("message_not_found", "Message not found.");
        await EnsureChannelAccessAsync(db, userId, target.ChannelId, cancellationToken);
        await EnsureNotMutedAsync(db, userId, timeProvider.GetUtcNow(), cancellationToken);
        var audience = await BuildAudienceAsync(db, target.ChannelId, cancellationToken);

        // In a private room the emoji is as private as the message: it is
        // sent as an envelope (SetEncryptedReactionAsync).
        if (audience.IsPrivate)
        {
            throw new ChatException("encryption_required", "Reactions in a private room are encrypted.");
        }

        var reactions = await ReactionStore.ToggleAsync(
            db,
            messageId,
            false,
            userId,
            emoji,
            cancellationToken);
        return new ChannelReactionUpdate(target.ChannelId, messageId, reactions, audience);
    }

    /// <summary>
    /// A member's reaction to an encrypted message in a private room, as an
    /// envelope (or null to take it back). The server learns that the member
    /// reacted, not with what.
    /// </summary>
    public async Task<ChannelEncryptedReactionUpdate> SetEncryptedReactionAsync(
        Guid userId,
        Guid messageId,
        string? encryptedContent,
        CancellationToken cancellationToken)
    {
        ReactionStore.EnsureReactionEnvelope(userId, encryptedContent);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var target = await db.Messages.AsNoTracking()
            .Where(message => message.Id == messageId && (message.ExpiresAt == null || message.ExpiresAt > now))
            .Select(message => new { message.ChannelId, Encrypted = message.EncryptedContent != null })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new ChatException("message_not_found", "Message not found.");
        await EnsureChannelAccessAsync(db, userId, target.ChannelId, cancellationToken);
        if (!target.Encrypted)
        {
            throw new ChatException("encrypted_content_invalid", "This message is not encrypted.");
        }

        await EnsureNotMutedAsync(db, userId, now, cancellationToken);
        var audience = await BuildAudienceAsync(db, target.ChannelId, cancellationToken);
        var stored = await ReactionStore.SetEncryptedAsync(db, messageId, false, userId, encryptedContent, now, cancellationToken);
        return new ChannelEncryptedReactionUpdate(
            new EncryptedReactionUpdateDto(messageId, false, target.ChannelId, userId, encryptedContent, stored),
            audience);
    }

    public async Task<ChannelMessageDelivery> EditAsync(
        Guid userId,
        Guid messageId,
        string? rawContent,
        CancellationToken cancellationToken)
    {
        var content = ChatText.Normalize(rawContent);
        if (!ChatText.IsValidMessage(content, _limits))
        {
            throw new ChatException("message_invalid", "The message is empty or too long.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var message = await db.Messages
            .Include(x => x.Author)
            .Include(x => x.Attachments)
            .FirstOrDefaultAsync(x => x.Id == messageId, cancellationToken)
            ?? throw new ChatException("message_not_found", "Message not found.");

        var actor = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(user => user.Id == userId, cancellationToken)
            ?? throw new ChatException("unauthorized", "Unknown user.");
        if (actor.BannedAt is not null)
        {
            throw new ChatException("banned", "This account is banned.");
        }
        // An edit is broadcast like a new message, so a mute must cover it too.
        if (actor.MutedUntil > timeProvider.GetUtcNow())
        {
            throw new ChatException("muted", "You are muted by a moderator.");
        }

        await EnsureChannelAccessAsync(db, userId, message.ChannelId, cancellationToken);
        var audience = await BuildAudienceAsync(db, message.ChannelId, cancellationToken);
        var canModerate = InfernoRoles.CanModerate(actor.Role);

        // Readable text would end up in an encrypted room: an encrypted
        // message is edited with a new envelope (EditEncryptedAsync).
        if (audience.IsPrivate || message.EncryptedContent is not null)
        {
            throw new ChatException("encrypted_message_readonly", "Encrypted messages are edited with a new envelope.");
        }

        if (message.AuthorId != userId && !CanModerateAuthor(actor.Role, message.Author.Role))
        {
            throw new ChatException("forbidden", "You cannot edit this message.");
        }

        if (message.AuthorId == userId &&
            timeProvider.GetUtcNow() - message.SentAt > EditWindow &&
            !canModerate)
        {
            throw new ChatException("edit_window_expired", "This message can no longer be edited.");
        }

        message.Content = content;
        message.EditedAt = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);

        return new ChannelMessageDelivery(DtoMapper.ToMessageDto(message), audience);
    }

    /// <summary>
    /// Replaces an encrypted message's envelope with a new one from its
    /// author: an edit. The server can read neither; the apps check that the
    /// new one is signed by the same account, made for the same message
    /// (nonce and send time) and newer than the one they show. Moderators
    /// cannot edit encrypted messages, only delete them.
    /// </summary>
    public async Task<ChannelMessageDelivery> EditEncryptedAsync(
        Guid userId,
        Guid messageId,
        string? encryptedContent,
        CancellationToken cancellationToken)
    {
        EnsureEditEnvelope(userId, encryptedContent);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var message = await db.Messages
            .Include(x => x.Author)
            .Include(x => x.Attachments)
            .FirstOrDefaultAsync(x => x.Id == messageId, cancellationToken);
        if (message is null || message.ExpiresAt <= timeProvider.GetUtcNow())
        {
            throw new ChatException("message_not_found", "Message not found.");
        }

        await EnsureChannelAccessAsync(db, userId, message.ChannelId, cancellationToken);
        if (message.AuthorId != userId)
        {
            throw new ChatException("forbidden", "Only the author can edit an encrypted message.");
        }

        EnsureCanEdit(message.Author, message.SentAt);
        if (message.EncryptedContent is null)
        {
            // A public room is never encrypted; an envelope there could
            // not be opened by anyone.
            throw new ChatException("encrypted_content_invalid", "This message is not encrypted.");
        }

        var audience = await BuildAudienceAsync(db, message.ChannelId, cancellationToken);
        message.EncryptedContent = encryptedContent;
        // The edit may be written under a newer key; the old one is then no
        // longer needed for this message. When it disappears does not change.
        message.SenderKeyId = SenderKeyOf(encryptedContent);
        message.EditedAt = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);

        return new ChannelMessageDelivery(DtoMapper.ToMessageDto(message), audience);
    }

    /// <summary>The checks on the new envelope of an edit, before anything is loaded.</summary>
    internal static void EnsureEditEnvelope(Guid authorId, string? encryptedContent)
    {
        if (string.IsNullOrWhiteSpace(encryptedContent))
        {
            throw new ChatException("encryption_required", "An encrypted message is edited with a new envelope.");
        }

        if (encryptedContent.Length > Inferno.Shared.Crypto.E2eeCrypto.MaxEnvelopeLength)
        {
            throw new ChatException("encrypted_content_too_large", "The encrypted message is too large.");
        }

        EnsureEnvelopeOf(authorId, encryptedContent);
    }

    /// <summary>The author may still edit: not banned or muted, and within <see cref="EditWindow"/>.</summary>
    internal void EnsureCanEdit(User author, DateTimeOffset sentAt)
    {
        var now = timeProvider.GetUtcNow();
        if (author.BannedAt is not null)
        {
            throw new ChatException("banned", "This account is banned.");
        }

        if (author.MutedUntil > now)
        {
            throw new ChatException("muted", "You are muted by a moderator.");
        }

        if (now - sentAt > EditWindow)
        {
            throw new ChatException("edit_window_expired", "This message can no longer be edited.");
        }
    }

    public async Task<ChannelMessageDeletion> DeleteAsync(
        Guid userId,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var message = await db.Messages
            .Include(x => x.Author)
            .Include(x => x.Attachments)
            .FirstOrDefaultAsync(x => x.Id == messageId, cancellationToken)
            ?? throw new ChatException("message_not_found", "Message not found.");

        var actor = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(user => user.Id == userId, cancellationToken)
            ?? throw new ChatException("unauthorized", "Unknown user.");
        if (actor.BannedAt is not null)
        {
            throw new ChatException("banned", "This account is banned.");
        }

        await EnsureChannelAccessAsync(db, userId, message.ChannelId, cancellationToken);
        var audience = await BuildAudienceAsync(db, message.ChannelId, cancellationToken);

        if (message.AuthorId != userId && !CanModerateAuthor(actor.Role, message.Author.Role))
        {
            throw new ChatException("forbidden", "You cannot delete this message.");
        }

        var storedFiles = message.Attachments.Select(item => item.StorageName).ToArray();
        await ReactionStore.DeleteForMessageAsync(db, message.Id, false, cancellationToken);
        db.Messages.Remove(message);
        await db.SaveChangesAsync(cancellationToken);
        attachments?.DeleteStoredFiles(storedFiles);
        return new ChannelMessageDeletion(message.ChannelId, message.Id, audience);
    }

    /// <summary>
    /// Same hierarchy as <c>ModerationService</c>: administrators may act on
    /// anyone's messages, moderators only on members' messages.
    /// </summary>
    /// <summary>
    /// A mute silences everything the rest of the server gets to see, not
    /// just messages: reactions, status texts and display names are
    /// broadcast too.
    /// </summary>
    internal static async Task EnsureNotMutedAsync(
        InfernoDbContext db,
        Guid userId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var mutedUntil = await db.Users.AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => user.MutedUntil)
            .FirstOrDefaultAsync(cancellationToken);
        if (mutedUntil > now)
        {
            throw new ChatException("muted", "You are muted by a moderator.");
        }
    }

    internal static bool CanModerateAuthor(string actorRole, string authorRole) =>
        InfernoRoles.IsAdmin(actorRole) ||
        (InfernoRoles.IsModerator(actorRole) && !InfernoRoles.CanModerate(authorRole));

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

    /// <summary>
    /// The server cannot read an envelope, but it can check that it is one
    /// in the only format there is and that it names its author. Anything
    /// else would end up as a message nobody can open.
    /// </summary>
    internal static void EnsureEnvelopeOf(Guid authorId, string encryptedContent)
    {
        if (Inferno.Shared.Crypto.E2eeV2Crypto.TryReadHeader(encryptedContent) is not { } header ||
            header.SenderUserId != authorId)
        {
            throw new ChatException("encrypted_content_invalid", "The encrypted message is not in the format this server accepts.");
        }
    }

    /// <summary>
    /// The sender key an envelope names (checked by <see cref="EnsureEnvelopeOf"/>
    /// before). The server keeps a key's shares for as long as something
    /// written under it is stored.
    /// </summary>
    internal static Guid? SenderKeyOf(string? encryptedContent) =>
        Inferno.Shared.Crypto.E2eeV2Crypto.TryReadHeader(encryptedContent)?.KeyId;

    /// <summary>
    /// Throws unless the user may see the room. Returns where the user's
    /// history there starts: for a private room the moment the user joined it.
    /// What was written before stays under sender keys the user never got, so
    /// the server does not hand it out at all, not even who wrote when.
    /// </summary>
    private static async Task<DateTimeOffset?> EnsureChannelAccessAsync(
        InfernoDbContext db,
        Guid userId,
        Guid channelId,
        CancellationToken cancellationToken)
    {
        var channel = await db.Channels.AsNoTracking()
            .Where(item => item.Id == channelId)
            .Select(item => new { item.IsPrivate })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new ChatException("channel_not_found", "Channel not found.");

        if (!channel.IsPrivate)
        {
            return null;
        }

        var joinedAt = await db.ChannelMembers.AsNoTracking()
            .Where(item => item.ChannelId == channelId && item.UserId == userId)
            .Select(item => (DateTimeOffset?)item.JoinedAt)
            .FirstOrDefaultAsync(cancellationToken);
        return joinedAt ?? throw new ChatException("forbidden", "You are not a member of this room.");
    }

    private static async Task<ChannelAudience> BuildAudienceAsync(
        InfernoDbContext db,
        Guid channelId,
        CancellationToken cancellationToken)
    {
        var isPrivate = await db.Channels.AsNoTracking()
            .Where(channel => channel.Id == channelId)
            .Select(channel => channel.IsPrivate)
            .FirstOrDefaultAsync(cancellationToken);
        if (!isPrivate)
        {
            return new ChannelAudience(channelId, false, []);
        }

        var members = await db.ChannelMembers.AsNoTracking()
            .Where(member => member.ChannelId == channelId)
            .Select(member => member.UserId)
            .ToListAsync(cancellationToken);
        return new ChannelAudience(channelId, true, members);
    }
}

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Inferno.Server.Data;
using Inferno.Shared;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Services;

/// <summary>
/// Shared persistence and validation for message reactions. Reactions are
/// metadata; they never decrypt or alter the referenced message.
/// </summary>
public static class ReactionStore
{
    public const int MaxEmojiLength = 16;

    public static string NormalizeEmoji(string? raw)
    {
        var emoji = (raw ?? string.Empty).Trim();
        if (emoji.Length is 0 or > MaxEmojiLength || !InfernoReactions.IsAllowed(emoji))
        {
            throw new ChatException("reaction_invalid", "This reaction is not supported.");
        }

        return emoji;
    }

    public static async Task<IReadOnlyList<ReactionDto>> ToggleAsync(
        InfernoDbContext db,
        Guid messageId,
        bool isWhisper,
        Guid userId,
        string emoji,
        CancellationToken cancellationToken)
    {
        var existing = await db.MessageReactions.FirstOrDefaultAsync(
            reaction => reaction.MessageId == messageId &&
                        reaction.IsWhisper == isWhisper &&
                        reaction.UserId == userId,
            cancellationToken);

        // A user may have only one reaction per message. Selecting a different
        // emoji moves the reaction; selecting the active emoji removes it.
        if (existing is null)
        {
            db.MessageReactions.Add(new MessageReaction
            {
                MessageId = messageId,
                IsWhisper = isWhisper,
                UserId = userId,
                Emoji = emoji,
                CreatedAt = DateTimeOffset.UtcNow
            });
        }
        else if (existing.Emoji == emoji)
        {
            db.MessageReactions.Remove(existing);
        }
        else
        {
            existing.Emoji = emoji;
            existing.CreatedAt = DateTimeOffset.UtcNow;
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (
            exception is DbUpdateConcurrencyException ||
            exception.InnerException is SqliteException { SqliteErrorCode: 19 })
        {
            // A concurrent toggle by the same user (a double click) won the
            // race: it inserted the row we wanted to insert, or removed or
            // changed the row we wanted to change. The user's latest intent is
            // already reflected; report the current state instead of a 500.
            db.ChangeTracker.Clear();
        }

        return await LoadAsync(db, messageId, isWhisper, userId, cancellationToken);
    }

    public static async Task<IReadOnlyList<ReactionDto>> LoadAsync(
        InfernoDbContext db,
        Guid messageId,
        bool isWhisper,
        Guid userId,
        CancellationToken cancellationToken) =>
        (await LoadManyAsync(db, [messageId], isWhisper, userId, cancellationToken))
            .GetValueOrDefault(messageId, []);

    public static async Task<Dictionary<Guid, IReadOnlyList<ReactionDto>>> LoadManyAsync(
        InfernoDbContext db,
        IReadOnlyCollection<Guid> messageIds,
        bool isWhisper,
        Guid userId,
        CancellationToken cancellationToken)
    {
        if (messageIds.Count == 0)
        {
            return [];
        }

        var ids = messageIds.Distinct().ToArray();
        var rows = await db.MessageReactions
            .AsNoTracking()
            .Where(reaction => reaction.IsWhisper == isWhisper && ids.Contains(reaction.MessageId) && reaction.Emoji != null)
            .Select(reaction => new { reaction.MessageId, reaction.UserId, Emoji = reaction.Emoji! })
            .ToListAsync(cancellationToken);

        return rows
            .GroupBy(row => row.MessageId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<ReactionDto>)group
                    .GroupBy(row => row.Emoji)
                    .Select(emojiGroup => new ReactionDto(
                        emojiGroup.Key,
                        emojiGroup.Count(),
                        emojiGroup.Any(row => row.UserId == userId)))
                    .OrderByDescending(reaction => reaction.Count)
                    .ThenBy(reaction => reaction.Emoji, StringComparer.Ordinal)
                    .ToArray());
    }

    /// <summary>The members' reaction envelopes of encrypted messages, by message.</summary>
    public static async Task<Dictionary<Guid, IReadOnlyList<EncryptedReactionDto>>> LoadEncryptedManyAsync(
        InfernoDbContext db,
        IReadOnlyCollection<Guid> messageIds,
        bool isWhisper,
        CancellationToken cancellationToken)
    {
        if (messageIds.Count == 0)
        {
            return [];
        }

        var ids = messageIds.Distinct().ToArray();
        var rows = await db.MessageReactions
            .AsNoTracking()
            .Where(reaction => reaction.IsWhisper == isWhisper && ids.Contains(reaction.MessageId) && reaction.EncryptedContent != null)
            .Select(reaction => new { reaction.MessageId, reaction.UserId, EncryptedContent = reaction.EncryptedContent!, reaction.CreatedAt })
            .ToListAsync(cancellationToken);
        return rows
            .GroupBy(row => row.MessageId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<EncryptedReactionDto>)group
                    .Select(row => new EncryptedReactionDto(row.UserId, row.EncryptedContent, row.CreatedAt))
                    .ToArray());
    }

    /// <summary>
    /// Stores a member's reaction envelope for an encrypted message, or
    /// removes it (<paramref name="encryptedContent"/> null). Returns when it
    /// was stored. The sender key the envelope names is kept with it: the
    /// key's shares stay as long as something written under it is stored.
    /// </summary>
    public static async Task<DateTimeOffset> SetEncryptedAsync(
        InfernoDbContext db,
        Guid messageId,
        bool isWhisper,
        Guid userId,
        string? encryptedContent,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var existing = await db.MessageReactions.FirstOrDefaultAsync(
            reaction => reaction.MessageId == messageId &&
                        reaction.IsWhisper == isWhisper &&
                        reaction.UserId == userId,
            cancellationToken);
        var senderKeyId = ChatService.SenderKeyOf(encryptedContent);
        if (encryptedContent is null)
        {
            if (existing is not null)
            {
                db.MessageReactions.Remove(existing);
            }
        }
        else if (existing is null)
        {
            db.MessageReactions.Add(new MessageReaction
            {
                MessageId = messageId,
                IsWhisper = isWhisper,
                UserId = userId,
                EncryptedContent = encryptedContent,
                SenderKeyId = senderKeyId,
                CreatedAt = now
            });
        }
        else
        {
            existing.Emoji = null;
            existing.EncryptedContent = encryptedContent;
            existing.SenderKeyId = senderKeyId;
            existing.CreatedAt = now;
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (
            exception is DbUpdateConcurrencyException ||
            exception.InnerException is SqliteException { SqliteErrorCode: 19 })
        {
            // A concurrent change by the same member won; each envelope
            // carries its own time, and the apps keep the later one.
            db.ChangeTracker.Clear();
        }

        return now;
    }

    /// <summary>The checks on a reaction envelope, before anything is loaded.</summary>
    public static void EnsureReactionEnvelope(Guid userId, string? encryptedContent)
    {
        if (encryptedContent is null)
        {
            return;
        }

        if (encryptedContent.Length > Inferno.Shared.Crypto.E2eeReactionPayload.MaxEnvelopeLength)
        {
            throw new ChatException("encrypted_content_too_large", "The encrypted reaction is too large.");
        }

        ChatService.EnsureEnvelopeOf(userId, encryptedContent);
    }

    public static Task DeleteForMessageAsync(
        InfernoDbContext db,
        Guid messageId,
        bool isWhisper,
        CancellationToken cancellationToken) =>
        db.MessageReactions
            .Where(reaction => reaction.MessageId == messageId && reaction.IsWhisper == isWhisper)
            .ExecuteDeleteAsync(cancellationToken);
}

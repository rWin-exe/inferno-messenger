using Microsoft.EntityFrameworkCore;
using Inferno.Server.Data;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Services;

/// <summary>The stored read state after a push, and whether the push moved it.</summary>
public sealed record ReadStateUpdate(ReadStateDto State, bool Advanced);

public sealed class ReadStateService(
    IDbContextFactory<InfernoDbContext> dbFactory,
    TimeProvider timeProvider)
{
    /// <summary>
    /// Records that the user has read a room or whisper up to
    /// <paramref name="readUpTo"/>: the send time of the newest message the
    /// client has shown, or null for "everything up to now".
    /// </summary>
    /// <remarks>
    /// The stored value is a watermark that only moves forward, so it is set
    /// with a conditional UPDATE instead of read-modify-write:
    /// <list type="bullet">
    /// <item>It never goes past the server's clock: a client clock running
    /// ahead must not mark messages read that do not exist yet.</item>
    /// <item>It never goes back: a push that a device buffered while offline,
    /// or that overtook a newer one, must not undo a newer read from another
    /// device.</item>
    /// </list>
    /// Using the server's clock for every push (the only behaviour before)
    /// let a delayed push mark messages read that arrived after the client
    /// had shown the conversation, on every device of the user.
    /// </remarks>
    public async Task<ReadStateUpdate> MarkReadAsync(
        Guid userId,
        Guid targetId,
        bool isWhisper,
        DateTimeOffset? readUpTo,
        CancellationToken cancellationToken)
    {
        if (targetId == Guid.Empty)
        {
            throw new ChatException("read_target_invalid", "Invalid read target.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await EnsureAccessAsync(db, userId, targetId, isWhisper, cancellationToken);
        return await UpsertAsync(db, userId, targetId, isWhisper, Watermark(readUpTo), cancellationToken);
    }

    /// <summary>
    /// <see cref="MarkReadAsync"/> for many conversations at once ("mark all
    /// as read"). Entries for conversations the user cannot access (deleted
    /// meanwhile, left, never a member) are skipped; the result holds one
    /// update per accepted conversation.
    /// </summary>
    public async Task<IReadOnlyList<ReadStateUpdate>> MarkManyAsync(
        Guid userId,
        IReadOnlyList<ReadMarkDto> marks,
        CancellationToken cancellationToken)
    {
        // One entry per conversation: the newest watermark, "up to now" (null)
        // above all.
        var newest = new Dictionary<(Guid TargetId, bool IsWhisper), DateTimeOffset?>();
        foreach (var mark in marks)
        {
            if (mark is null || mark.TargetId == Guid.Empty)
            {
                continue;
            }

            var key = (mark.TargetId, mark.IsWhisper);
            if (!newest.TryGetValue(key, out var existing) ||
                (existing is { } current && (mark.ReadUpTo is null || mark.ReadUpTo > current)))
            {
                newest[key] = mark.ReadUpTo;
            }
        }

        if (newest.Count == 0)
        {
            return [];
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var channelIds = newest.Keys.Where(key => !key.IsWhisper).Select(key => key.TargetId).ToArray();
        var whisperIds = newest.Keys.Where(key => key.IsWhisper).Select(key => key.TargetId).ToArray();
        var accessibleChannels = channelIds.Length == 0
            ? []
            : (await db.Channels.AsNoTracking()
                .Where(channel => channelIds.Contains(channel.Id) &&
                                  (!channel.IsPrivate || channel.Members.Any(member => member.UserId == userId)))
                .Select(channel => channel.Id)
                .ToListAsync(cancellationToken)).ToHashSet();
        var accessibleWhispers = whisperIds.Length == 0
            ? []
            : (await db.DirectConversations.AsNoTracking()
                .Where(conversation => whisperIds.Contains(conversation.Id) &&
                                       (conversation.UserLowId == userId || conversation.UserHighId == userId))
                .Select(conversation => conversation.Id)
                .ToListAsync(cancellationToken)).ToHashSet();

        var updates = new List<ReadStateUpdate>(newest.Count);
        foreach (var ((targetId, isWhisper), readUpTo) in newest)
        {
            var accessible = isWhisper ? accessibleWhispers.Contains(targetId) : accessibleChannels.Contains(targetId);
            if (accessible)
            {
                updates.Add(await UpsertAsync(db, userId, targetId, isWhisper, Watermark(readUpTo), cancellationToken));
            }
        }

        return updates;
    }

    /// <summary>
    /// The watermark to store: the requested one, but never later than the
    /// server's clock (a client clock running ahead must not mark messages
    /// read that do not exist yet).
    /// </summary>
    private DateTimeOffset Watermark(DateTimeOffset? readUpTo)
    {
        var now = timeProvider.GetUtcNow();
        return readUpTo is { } requested && requested < now ? requested.ToUniversalTime() : now;
    }

    private static async Task<ReadStateUpdate> UpsertAsync(
        InfernoDbContext db,
        Guid userId,
        Guid targetId,
        bool isWhisper,
        DateTimeOffset watermark,
        CancellationToken cancellationToken)
    {
        if (await AdvanceAsync(db, userId, targetId, isWhisper, watermark, cancellationToken))
        {
            return new ReadStateUpdate(new ReadStateDto(targetId, isWhisper, watermark), Advanced: true);
        }

        if (await ReadStoredAsync(db, userId, targetId, isWhisper, cancellationToken) is { } stored)
        {
            // The row can have appeared between the two statements, written
            // by another device with an older watermark. Taking it for the
            // answer then lost this (newer) one.
            if (stored < watermark &&
                await AdvanceAsync(db, userId, targetId, isWhisper, watermark, cancellationToken))
            {
                return new ReadStateUpdate(new ReadStateDto(targetId, isWhisper, watermark), Advanced: true);
            }

            stored = await ReadStoredAsync(db, userId, targetId, isWhisper, cancellationToken) ?? stored;
            return new ReadStateUpdate(new ReadStateDto(targetId, isWhisper, stored), Advanced: false);
        }

        db.ReadStates.Add(new ReadState
        {
            UserId = userId,
            IsWhisper = isWhisper,
            TargetId = targetId,
            LastReadAt = watermark
        });

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return new ReadStateUpdate(new ReadStateDto(targetId, isWhisper, watermark), Advanced: true);
        }
        catch (DbUpdateException)
        {
            // Another device (or the room list creating its baseline) won
            // the insert race. Move its row forward if ours is newer.
            db.ChangeTracker.Clear();
            var advanced = await AdvanceAsync(db, userId, targetId, isWhisper, watermark, cancellationToken);
            var current = await ReadStoredAsync(db, userId, targetId, isWhisper, cancellationToken);
            if (current is null)
            {
                throw;
            }

            return new ReadStateUpdate(new ReadStateDto(targetId, isWhisper, current.Value), advanced);
        }
    }

    private static async Task EnsureAccessAsync(
        InfernoDbContext db,
        Guid userId,
        Guid targetId,
        bool isWhisper,
        CancellationToken cancellationToken)
    {
        if (isWhisper)
        {
            var participant = await db.DirectConversations.AsNoTracking().AnyAsync(
                conversation => conversation.Id == targetId &&
                                (conversation.UserLowId == userId || conversation.UserHighId == userId),
                cancellationToken);
            if (!participant)
            {
                throw new ChatException("whisper_not_found", "Conversation not found.");
            }

            return;
        }

        var channel = await db.Channels.AsNoTracking()
            .Where(item => item.Id == targetId)
            .Select(item => new { item.IsPrivate })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new ChatException("channel_not_found", "Channel not found.");
        if (channel.IsPrivate &&
            !await db.ChannelMembers.AnyAsync(
                member => member.ChannelId == targetId && member.UserId == userId,
                cancellationToken))
        {
            throw new ChatException("forbidden", "You are not a member of this room.");
        }
    }

    private static async Task<bool> AdvanceAsync(
        InfernoDbContext db,
        Guid userId,
        Guid targetId,
        bool isWhisper,
        DateTimeOffset watermark,
        CancellationToken cancellationToken) =>
        await db.ReadStates
            .Where(state => state.UserId == userId &&
                            state.IsWhisper == isWhisper &&
                            state.TargetId == targetId &&
                            state.LastReadAt < watermark)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(state => state.LastReadAt, watermark),
                cancellationToken) > 0;

    private static Task<DateTimeOffset?> ReadStoredAsync(
        InfernoDbContext db,
        Guid userId,
        Guid targetId,
        bool isWhisper,
        CancellationToken cancellationToken) =>
        db.ReadStates.AsNoTracking()
            .Where(state => state.UserId == userId &&
                            state.IsWhisper == isWhisper &&
                            state.TargetId == targetId)
            .Select(state => (DateTimeOffset?)state.LastReadAt)
            .FirstOrDefaultAsync(cancellationToken);
}

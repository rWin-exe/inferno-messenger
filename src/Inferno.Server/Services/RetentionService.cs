using Microsoft.EntityFrameworkCore;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Services;

/// <summary>
/// Deletes messages older than the configured retention (and changes of the
/// disappearing-message timer as old as they are), and what is left over
/// from deleted messages, expired credentials, ended sessions and old
/// security notices. The sender keys of the deleted messages follow with
/// <see cref="DisappearingMessageSweeper"/> once nothing names them any more.
/// </summary>
public sealed class RetentionService(
    IDbContextFactory<InfernoDbContext> dbFactory,
    InfernoOptions options,
    TimeProvider timeProvider,
    AttachmentService attachments,
    ServerJobStatus status,
    ILogger<RetentionService> logger) : BackgroundService
{
    private readonly ServerJob _job = status.Job(ServerJobIds.Retention);
    private DateTimeOffset _nextOrphanReactionSweepAt = DateTimeOffset.MinValue;

    /// <summary>How often the safety net for reactions without a message runs; shorter in tests.</summary>
    internal TimeSpan OrphanReactionInterval { get; init; } = TimeSpan.FromDays(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMinutes(Math.Clamp(options.Retention.SweepMinutes, 5, 1440));
        await SafeSweepAsync(stoppingToken);

        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await SafeSweepAsync(stoppingToken);
        }
    }

    private async Task SafeSweepAsync(CancellationToken cancellationToken)
    {
        try
        {
            await SweepAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            // Keep the maintenance loop alive after a transient SQLite/file
            // failure; the next tick retries the sweep.
            logger.LogError(exception, "Retention sweep failed; retrying on the next interval.");
            _job.Failed(exception);
        }
    }

    /// <summary>Rows per delete statement; writers get in between batches.</summary>
    internal const int DeleteBatchSize = 2_000;

    /// <summary>
    /// How long an ended session is kept: its refresh tokens go with it, and
    /// until then one of them presented again is merely invalid.
    /// </summary>
    internal static readonly TimeSpan EndedSessionLifetime = TimeSpan.FromDays(30);

    /// <summary>
    /// One sweep. The steps are independent: one failing (a locked file, a
    /// bad option) no longer skips the cleanup that follows it, and large
    /// deletes run in batches so the first sweep after enabling retention on
    /// a big database does not hold the write lock for many seconds. The
    /// sweep reports as failed when any step failed, with the first failure.
    /// </summary>
    internal async Task SweepAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        (string Name, Func<CancellationToken, Task> Run)[] steps =
        [
            ("room messages", token => DeleteRoomMessagesAsync(now, token)),
            ("whisper messages", token => DeleteWhisperMessagesAsync(now, token)),
            ("timer changes", token => DeleteTimerChangesAsync(now, token)),
            ("orphaned reactions", token => DeleteOrphanedReactionsAsync(now, token)),
            ("expired invites and sessions", token => DeleteExpiredCredentialsAsync(now, token)),
            ("ended sessions and old security notices", token => DeleteEndedSessionsAndNoticesAsync(now, token)),
            ("unattached uploads", attachments.CleanupOrphansAsync),
            ("orphaned files", attachments.CleanupOrphanFilesAsync)
        ];
        Exception? failure = null;
        foreach (var step in steps)
        {
            var stepFailure = await RunStepAsync(step.Name, step.Run, cancellationToken);
            failure ??= stepFailure;
        }

        if (failure is null)
        {
            _job.Succeeded();
        }
        else
        {
            _job.Failed(failure);
        }
    }

    /// <returns>The exception the step failed with; null when it worked.</returns>
    private async Task<Exception?> RunStepAsync(string name, Func<CancellationToken, Task> step, CancellationToken cancellationToken)
    {
        try
        {
            await step(cancellationToken);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Retention step '{Step}' failed; the other steps still run.", name);
            return exception;
        }
    }

    private async Task DeleteRoomMessagesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (options.Retention.ChatDays <= 0)
        {
            return;
        }

        var cutoff = now.AddDays(-options.Retention.ChatDays);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var removed = await DeleteWithReactionsAsync(
            db,
            () => db.Messages
                .Where(message => message.SentAt < cutoff)
                .OrderBy(message => message.SentAt)
                .Select(message => message.Id)
                .Take(DeleteBatchSize),
            ids => db.Messages.Where(message => ids.Contains(message.Id)),
            isWhisper: false,
            cancellationToken);
        if (removed > 0)
        {
            logger.LogInformation("Retention removed {Count} room messages.", removed);
        }
    }

    private async Task DeleteWhisperMessagesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (options.Retention.WhisperDays <= 0)
        {
            return;
        }

        var cutoff = now.AddDays(-options.Retention.WhisperDays);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var removed = await DeleteWithReactionsAsync(
            db,
            () => db.DirectMessages
                .Where(message => message.SentAt < cutoff)
                .OrderBy(message => message.SentAt)
                .Select(message => message.Id)
                .Take(DeleteBatchSize),
            ids => db.DirectMessages.Where(message => ids.Contains(message.Id)),
            isWhisper: true,
            cancellationToken);
        if (removed > 0)
        {
            logger.LogInformation("Retention removed {Count} whisper messages.", removed);
        }

        var staleConversations = await db.DirectConversations
            .AsNoTracking()
            .Where(conversation =>
                conversation.LastMessageAt != null &&
                conversation.LastMessageAt < cutoff)
            .Select(conversation => conversation.Id)
            .ToListAsync(cancellationToken);

        foreach (var conversationId in staleConversations)
        {
            // One short write transaction per conversation: a whisper sent
            // while the retention runs is either already the newest message
            // here or writes its own summary afterwards, never overwritten
            // with the older state read before it.
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await WhisperService.RefreshSummaryAsync(db, conversationId, now, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
    }

    /// <summary>
    /// The history of a conversation's timer is as old as its messages may
    /// get: a room's changes go after <c>ChatDays</c>, a whisper's after
    /// <c>WhisperDays</c>. The table is small (a change costs as much as a
    /// message), so one statement per kind.
    /// </summary>
    private async Task DeleteTimerChangesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var removed = 0;
        if (options.Retention.ChatDays > 0)
        {
            var cutoff = now.AddDays(-options.Retention.ChatDays);
            removed += await db.TimerChanges
                .Where(change => change.ChannelId != null && change.SetAt < cutoff)
                .ExecuteDeleteAsync(cancellationToken);
        }

        if (options.Retention.WhisperDays > 0)
        {
            var cutoff = now.AddDays(-options.Retention.WhisperDays);
            removed += await db.TimerChanges
                .Where(change => change.DirectConversationId != null && change.SetAt < cutoff)
                .ExecuteDeleteAsync(cancellationToken);
        }

        if (removed > 0)
        {
            logger.LogInformation("Retention removed {Count} changes of disappearing-message timers.", removed);
        }
    }

    /// <summary>
    /// A safety net, once a day: reactions reference room and whisper
    /// messages without a foreign key (one table for both). Retention and the
    /// sweeper of disappearing messages delete them with their messages;
    /// what is left comes from rarer paths (a room or an account deleted).
    /// The search goes through every reaction, so not on every sweep.
    /// </summary>
    private async Task DeleteOrphanedReactionsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (now < _nextOrphanReactionSweepAt)
        {
            return;
        }

        _nextOrphanReactionSweepAt = now + OrphanReactionInterval;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var orphanedReactions = await db.MessageReactions
            .Where(reaction =>
                (!reaction.IsWhisper && !db.Messages.Any(message => message.Id == reaction.MessageId)) ||
                (reaction.IsWhisper && !db.DirectMessages.Any(message => message.Id == reaction.MessageId)))
            .ExecuteDeleteAsync(cancellationToken);
        if (orphanedReactions > 0)
        {
            logger.LogInformation("Retention removed {Count} orphaned reactions.", orphanedReactions);
        }
    }

    private async Task DeleteExpiredCredentialsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var expiredInvites = await db.Invites
            .Where(invite => invite.ExpiresAt < now.AddDays(-7))
            .ExecuteDeleteAsync(cancellationToken);
        var expiredTokens = await db.RefreshTokens
            .Where(token => token.ExpiresAt < now.AddDays(-7))
            .ExecuteDeleteAsync(cancellationToken);

        if (expiredInvites > 0 || expiredTokens > 0)
        {
            logger.LogInformation("Retention removed {Invites} expired invites and {Tokens} expired refresh tokens.",
                expiredInvites, expiredTokens);
        }
    }

    private async Task DeleteEndedSessionsAndNoticesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);

        // A session whose refresh tokens have all run out can never come
        // back: it ends as expired and leaves the account's device list.
        var expired = await db.UserSessions
            .Where(session =>
                session.RevokedAt == null &&
                !db.RefreshTokens.Any(token =>
                    token.SessionId == session.Id && token.RevokedAt == null && token.ExpiresAt > now))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(session => session.RevokedAt, now)
                .SetProperty(session => session.RevokedReason, "expired"), cancellationToken);
        var sessionCutoff = now - EndedSessionLifetime;
        var ended = await db.UserSessions
            .Where(session => session.RevokedAt != null && session.RevokedAt < sessionCutoff)
            .ExecuteDeleteAsync(cancellationToken);
        var noticeCutoff = now - SecurityNotifier.Lifetime;
        var notices = await db.SecurityNotices
            .Where(notice => notice.CreatedAt < noticeCutoff)
            .ExecuteDeleteAsync(cancellationToken);

        if (expired > 0 || ended > 0 || notices > 0)
        {
            logger.LogInformation(
                "Retention ended {Expired} expired sessions and removed {Ended} ended sessions and {Notices} old security notices.",
                expired,
                ended,
                notices);
        }
    }

    /// <summary>
    /// Deletes messages batch by batch, each batch together with its
    /// reactions in one transaction (they have no foreign key to cascade).
    /// </summary>
    private static async Task<int> DeleteWithReactionsAsync<T>(
        InfernoDbContext db,
        Func<IQueryable<Guid>> nextIds,
        Func<List<Guid>, IQueryable<T>> messages,
        bool isWhisper,
        CancellationToken cancellationToken)
    {
        var total = 0;
        while (true)
        {
            var ids = await nextIds().ToListAsync(cancellationToken);
            if (ids.Count == 0)
            {
                return total;
            }

            await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
            {
                await db.MessageReactions
                    .Where(reaction => reaction.IsWhisper == isWhisper && ids.Contains(reaction.MessageId))
                    .ExecuteDeleteAsync(cancellationToken);
                total += await messages(ids).ExecuteDeleteAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            if (ids.Count < DeleteBatchSize)
            {
                return total;
            }

            // Each batch commits on its own; let waiting writers in.
            await Task.Yield();
        }
    }
}

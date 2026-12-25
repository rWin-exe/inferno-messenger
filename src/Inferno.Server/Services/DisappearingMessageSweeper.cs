using Microsoft.EntityFrameworkCore;
using Inferno.Server.Data;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Services;

/// <summary>
/// Deletes what disappears and what nothing needs any more.
/// <list type="bullet">
/// <item>Every <see cref="MessageInterval"/>: room messages and whispers
/// whose time is up (<c>ExpiresAt</c>), with their attachments (rows and
/// files) and reactions; a whisper conversation's summary then points at
/// the newest message left.</item>
/// <item>Every <see cref="KeyInterval"/>: sender key shares and vault
/// entries of keys that no stored message or reaction names any more
/// (<see cref="SenderKeyService.CleanupAsync"/>,
/// <see cref="VaultService.CleanupAsync"/>), and those of conversations
/// and accounts that are gone.</item>
/// </list>
/// Both run once at start, so what expired while the server was down goes
/// first. The apps delete expired messages on their own; nobody is told.
/// </summary>
public sealed class DisappearingMessageSweeper(
    IDbContextFactory<InfernoDbContext> dbFactory,
    AttachmentService attachments,
    SenderKeyService senderKeys,
    VaultService vault,
    TimeProvider timeProvider,
    ServerJobStatus status,
    ILogger<DisappearingMessageSweeper> logger) : BackgroundService
{
    private readonly ServerJob _job = status.Job(ServerJobIds.DisappearingMessages);

    /// <summary>Messages deleted in one write transaction; writers get in between batches.</summary>
    internal const int BatchSize = 500;

    /// <summary>How often messages whose time is up are deleted (replaceable in tests).</summary>
    internal TimeSpan MessageInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often keys nothing needs any more are removed (replaceable in tests).</summary>
    internal TimeSpan KeyInterval { get; init; } = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Not on the start path of the host.
        await Task.Yield();
        var keysDue = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(MessageInterval, timeProvider);
        try
        {
            do
            {
                var now = timeProvider.GetUtcNow();
                var failure = await RunAsync("expired messages", token => DeleteExpiredAsync(now, token), stoppingToken);
                if (now >= keysDue)
                {
                    var keys = await RunAsync("sender keys", token => senderKeys.CleanupAsync(now, token), stoppingToken);
                    var entries = await RunAsync("vault entries", token => vault.CleanupAsync(now, token), stoppingToken);
                    failure ??= keys ?? entries;
                    keysDue = now + KeyInterval;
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
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <returns>The exception the step failed with; null when it worked.</returns>
    private async Task<Exception?> RunAsync(string step, Func<CancellationToken, Task> work, CancellationToken cancellationToken)
    {
        try
        {
            await work(cancellationToken);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // A locked database or file must not end the loop; the next
            // tick tries again.
            logger.LogError(exception, "Sweep step '{Step}' failed; retrying on the next interval.", step);
            return exception;
        }
    }

    /// <summary>Deletes every room message and whisper whose time is up at <paramref name="now"/>.</summary>
    /// <returns>The number of messages deleted.</returns>
    internal async Task<int> DeleteExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var rooms = await DeleteExpiredRoomMessagesAsync(now, cancellationToken);
        var whispers = await DeleteExpiredWhispersAsync(now, cancellationToken);
        if (rooms + whispers > 0)
        {
            logger.LogInformation(
                "Removed {Rooms} room messages and {Whispers} whispers whose time was up.",
                rooms,
                whispers);
        }

        return rooms + whispers;
    }

    private async Task<int> DeleteExpiredRoomMessagesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var total = 0;
        while (true)
        {
            var batch = await db.Messages.AsNoTracking()
                .Where(message => message.ExpiresAt <= now)
                .OrderBy(message => message.ExpiresAt)
                .Select(message => message.Id)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);
            if (batch.Count == 0)
            {
                return total;
            }

            // A message gets no attachments after it was sent: the list is
            // complete before the transaction.
            var files = await db.Attachments.AsNoTracking()
                .Where(attachment => attachment.MessageId != null && batch.Contains(attachment.MessageId.Value))
                .Select(attachment => attachment.StorageName)
                .ToListAsync(cancellationToken);
            await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
            {
                // Reactions reference messages without a foreign key.
                await db.MessageReactions
                    .Where(reaction => !reaction.IsWhisper && batch.Contains(reaction.MessageId))
                    .ExecuteDeleteAsync(cancellationToken);
                await db.Attachments
                    .Where(attachment => attachment.MessageId != null && batch.Contains(attachment.MessageId.Value))
                    .ExecuteDeleteAsync(cancellationToken);
                total += await db.Messages
                    .Where(message => batch.Contains(message.Id))
                    .ExecuteDeleteAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            attachments.DeleteStoredFiles(files);
            if (batch.Count < BatchSize)
            {
                return total;
            }

            await Task.Yield();
        }
    }

    private async Task<int> DeleteExpiredWhispersAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var total = 0;
        while (true)
        {
            var batch = await db.DirectMessages.AsNoTracking()
                .Where(message => message.ExpiresAt <= now)
                .OrderBy(message => message.ExpiresAt)
                .Select(message => new { message.Id, message.ConversationId })
                .Take(BatchSize)
                .ToListAsync(cancellationToken);
            if (batch.Count == 0)
            {
                return total;
            }

            var ids = batch.Select(message => message.Id).ToArray();
            var files = await db.Attachments.AsNoTracking()
                .Where(attachment => attachment.DirectMessageId != null && ids.Contains(attachment.DirectMessageId.Value))
                .Select(attachment => attachment.StorageName)
                .ToListAsync(cancellationToken);
            await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
            {
                await db.MessageReactions
                    .Where(reaction => reaction.IsWhisper && ids.Contains(reaction.MessageId))
                    .ExecuteDeleteAsync(cancellationToken);
                await db.Attachments
                    .Where(attachment => attachment.DirectMessageId != null && ids.Contains(attachment.DirectMessageId.Value))
                    .ExecuteDeleteAsync(cancellationToken);
                total += await db.DirectMessages
                    .Where(message => ids.Contains(message.Id))
                    .ExecuteDeleteAsync(cancellationToken);

                // In the same transaction: a whisper sent meanwhile is
                // either the newest message here already or writes its own
                // summary afterwards.
                foreach (var conversationId in batch.Select(message => message.ConversationId).Distinct())
                {
                    await WhisperService.RefreshSummaryAsync(db, conversationId, now, cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
            }

            attachments.DeleteStoredFiles(files);
            if (batch.Count < BatchSize)
            {
                return total;
            }

            await Task.Yield();
        }
    }
}

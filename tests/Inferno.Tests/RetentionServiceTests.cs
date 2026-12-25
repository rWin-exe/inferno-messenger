using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Tests;

public sealed class RetentionServiceTests : IDisposable
{
    private readonly SqliteTestFactory _factory = new();
    private readonly string _dataDirectory = Path.Combine(
        Path.GetTempPath(),
        $"inferno-retention-test-{Guid.NewGuid():N}");
    private readonly Guid _alice = Guid.NewGuid();
    private readonly Guid _bob = Guid.NewGuid();
    private readonly Guid _channel = Guid.NewGuid();

    public RetentionServiceTests()
    {
        Directory.CreateDirectory(_dataDirectory);
        using var db = _factory.CreateDbContext();
        db.Users.AddRange(CreateUser(_alice, "alice"), CreateUser(_bob, "bob"));
        db.Channels.Add(new Channel
        {
            Id = _channel,
            Name = "lobby",
            Position = 0,
            IsDefault = true,
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task Sweep_RemovesExpiredMessages_TheirReactions_AndClearsWhisperPreview()
    {
        var now = DateTimeOffset.UtcNow;
        var oldRoomMessage = Guid.NewGuid();
        var freshRoomMessage = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var oldWhisper = Guid.NewGuid();
        var encryptedWhisper = Guid.NewGuid();

        await using (var db = _factory.CreateDbContext())
        {
            db.Messages.AddRange(
                new Message
                {
                    Id = oldRoomMessage,
                    ChannelId = _channel,
                    AuthorId = _alice,
                    Content = "alt",
                    SentAt = now.AddDays(-10)
                },
                new Message
                {
                    Id = freshRoomMessage,
                    ChannelId = _channel,
                    AuthorId = _alice,
                    Content = "neu",
                    SentAt = now
                });

            var (low, high) = _alice.CompareTo(_bob) < 0 ? (_alice, _bob) : (_bob, _alice);
            db.DirectConversations.Add(new DirectConversation
            {
                Id = conversationId,
                UserLowId = low,
                UserHighId = high,
                CreatedAt = now.AddDays(-40),
                LastMessageAt = now.AddDays(-30),
                LastMessageId = oldWhisper
            });
            db.DirectMessages.AddRange(
                new DirectMessage
                {
                    Id = encryptedWhisper,
                    ConversationId = conversationId,
                    AuthorId = _bob,
                    EncryptedContent = TestEnvelopes.For(_bob),
                    SentAt = now.AddDays(-35)
                },
                new DirectMessage
                {
                    Id = oldWhisper,
                    ConversationId = conversationId,
                    AuthorId = _alice,
                    EncryptedContent = TestEnvelopes.For(_alice),
                    SentAt = now.AddDays(-30)
                });

            db.MessageReactions.AddRange(
                Reaction(oldRoomMessage, isWhisper: false),
                Reaction(freshRoomMessage, isWhisper: false),
                Reaction(oldWhisper, isWhisper: true),
                Reaction(encryptedWhisper, isWhisper: true));
            await db.SaveChangesAsync();
        }

        var options = new InfernoOptions
        {
            DataDirectory = _dataDirectory,
            Retention = new RetentionOptions { ChatDays = 7, WhisperDays = 14 }
        };
        var service = new RetentionService(
            _factory,
            options,
            TimeProvider.System,
            new AttachmentService(_factory, options, TimeProvider.System, NullLogger<AttachmentService>.Instance),
            new ServerJobStatus(TimeProvider.System),
            NullLogger<RetentionService>.Instance);

        await service.SweepAsync(CancellationToken.None);

        await using var verify = _factory.CreateDbContext();
        Assert.Equal([freshRoomMessage], await verify.Messages.Select(item => item.Id).ToListAsync());
        Assert.Empty(await verify.DirectMessages.ToListAsync());
        Assert.Equal(
            [freshRoomMessage],
            await verify.MessageReactions.Select(item => item.MessageId).ToListAsync());

        var conversation = await verify.DirectConversations.SingleAsync();
        Assert.Null(conversation.LastMessageId);
        Assert.Null(conversation.LastMessageAt);
    }

    [Fact]
    public async Task Old_messages_take_their_reactions_with_them_without_waiting_for_the_daily_search()
    {
        var now = DateTimeOffset.UtcNow;
        var options = new InfernoOptions
        {
            DataDirectory = _dataDirectory,
            Retention = new RetentionOptions { ChatDays = 7, WhisperDays = 14 }
        };
        var service = new RetentionService(
            _factory,
            options,
            TimeProvider.System,
            new AttachmentService(_factory, options, TimeProvider.System, NullLogger<AttachmentService>.Instance),
            new ServerJobStatus(TimeProvider.System),
            NullLogger<RetentionService>.Instance);

        // The first sweep runs the daily search for reactions without a
        // message; the second, minutes later, does not.
        await service.SweepAsync(CancellationToken.None);

        var oldRoomMessage = Guid.NewGuid();
        var keptRoomMessage = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var oldWhisper = Guid.NewGuid();
        await using (var db = _factory.CreateDbContext())
        {
            db.Messages.AddRange(
                new Message { Id = oldRoomMessage, ChannelId = _channel, AuthorId = _alice, Content = "alt", SentAt = now.AddDays(-10) },
                new Message { Id = keptRoomMessage, ChannelId = _channel, AuthorId = _alice, Content = "neu", SentAt = now });
            var (low, high) = _alice.CompareTo(_bob) < 0 ? (_alice, _bob) : (_bob, _alice);
            db.DirectConversations.Add(new DirectConversation
            {
                Id = conversationId,
                UserLowId = low,
                UserHighId = high,
                CreatedAt = now.AddDays(-40),
                LastMessageAt = now.AddDays(-30),
                LastMessageId = oldWhisper
            });
            db.DirectMessages.Add(new DirectMessage
            {
                Id = oldWhisper,
                ConversationId = conversationId,
                AuthorId = _alice,
                EncryptedContent = TestEnvelopes.For(_alice),
                SentAt = now.AddDays(-30)
            });
            db.MessageReactions.AddRange(
                Reaction(oldRoomMessage, isWhisper: false),
                Reaction(keptRoomMessage, isWhisper: false),
                Reaction(oldWhisper, isWhisper: true));
            await db.SaveChangesAsync();
        }

        await service.SweepAsync(CancellationToken.None);

        await using var verify = _factory.CreateDbContext();
        Assert.Equal([keptRoomMessage], await verify.Messages.Select(item => item.Id).ToListAsync());
        Assert.Equal([keptRoomMessage], await verify.MessageReactions.Select(item => item.MessageId).ToListAsync());
    }

    [Fact]
    public async Task Sweep_deletes_more_than_one_batch_and_keeps_fresh_messages()
    {
        var now = DateTimeOffset.UtcNow;
        var total = RetentionService.DeleteBatchSize * 2 + 17;
        await using (var db = _factory.CreateDbContext())
        {
            for (var index = 0; index < total; index++)
            {
                db.Messages.Add(new Message
                {
                    Id = Guid.NewGuid(),
                    ChannelId = _channel,
                    AuthorId = _alice,
                    Content = $"old {index}",
                    SentAt = now.AddDays(-30).AddSeconds(index)
                });
            }

            db.Messages.Add(new Message
            {
                Id = Guid.NewGuid(),
                ChannelId = _channel,
                AuthorId = _alice,
                Content = "fresh",
                SentAt = now
            });
            await db.SaveChangesAsync();
        }

        var options = new InfernoOptions
        {
            DataDirectory = _dataDirectory,
            Retention = new RetentionOptions { ChatDays = 7 }
        };
        var service = new RetentionService(
            _factory,
            options,
            TimeProvider.System,
            new AttachmentService(_factory, options, TimeProvider.System, NullLogger<AttachmentService>.Instance),
            new ServerJobStatus(TimeProvider.System),
            NullLogger<RetentionService>.Instance);

        await service.SweepAsync(CancellationToken.None);

        await using var verify = _factory.CreateDbContext();
        Assert.Equal(["fresh"], await verify.Messages.Select(item => item.Content).ToListAsync());
    }

    public void Dispose()
    {
        _factory.Dispose();
        try
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    private MessageReaction Reaction(Guid messageId, bool isWhisper) => new()
    {
        MessageId = messageId,
        IsWhisper = isWhisper,
        UserId = _bob,
        Emoji = "👍",
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static User CreateUser(Guid id, string username) => new()
    {
        Id = id,
        Username = username,
        DisplayName = username,
        PasswordHash = "not-used",
        Role = InfernoRoles.Member,
        Accent = "#F2A65A",
        CreatedAt = DateTimeOffset.UtcNow,
        LastSeenAt = DateTimeOffset.UtcNow
    };

    [Fact]
    public async Task A_step_that_fails_shows_in_the_server_status_while_the_other_steps_still_run()
    {
        var locked = new LockedTable("invites");
        using var factory = new SqliteTestFactory(locked);
        var now = DateTimeOffset.UtcNow;
        await using (var db = factory.CreateDbContext())
        {
            db.Users.Add(CreateUser(_alice, "alice"));
            db.Channels.Add(new Channel { Id = _channel, Name = "lobby", Position = 0, IsDefault = true, CreatedAt = now });
            db.Messages.Add(new Message { Id = Guid.NewGuid(), ChannelId = _channel, AuthorId = _alice, Content = "old", SentAt = now.AddDays(-10) });
            await db.SaveChangesAsync();
        }

        var options = new InfernoOptions
        {
            DataDirectory = _dataDirectory,
            Retention = new RetentionOptions { ChatDays = 7 }
        };
        var jobs = new ServerJobStatus(TimeProvider.System);
        var service = new RetentionService(
            factory,
            options,
            TimeProvider.System,
            new AttachmentService(factory, options, TimeProvider.System, NullLogger<AttachmentService>.Instance),
            jobs,
            NullLogger<RetentionService>.Instance);

        await service.SweepAsync(CancellationToken.None);

        var failing = Assert.Single(jobs.Snapshot());
        Assert.Equal(ServerJobIds.Retention, failing.Id);
        Assert.Equal(ServerJobStates.Failing, failing.State);
        Assert.Equal(ServerJobFailures.DatabaseBusy, failing.FailureCode);
        await using (var verify = factory.CreateDbContext())
        {
            Assert.Empty(await verify.Messages.ToListAsync());
        }

        locked.Locked = false;
        await service.SweepAsync(CancellationToken.None);
        Assert.Equal(ServerJobStates.Ok, Assert.Single(jobs.Snapshot()).State);
    }

    /// <summary>Deletes from one table fail as if another process held the database.</summary>
    private sealed class LockedTable(string table) : DbCommandInterceptor
    {
        public volatile bool Locked = true;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            Locked &&
            command.CommandText.StartsWith("DELETE", StringComparison.Ordinal) &&
            command.CommandText.Contains($"\"{table}\"", StringComparison.Ordinal)
                ? throw new SqliteException("database is locked", 5)
                : base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    [Theory]
    [InlineData(false, "IX_messages_SentAt")]
    [InlineData(true, "IX_direct_messages_SentAt")]
    public void Finding_what_is_older_than_the_cutoff_uses_the_index_on_the_send_time(bool whispers, string index)
    {
        using var factory = new SqliteTestFactory();
        using var db = factory.CreateDbContext();
        var cutoff = DateTimeOffset.UtcNow.AddDays(-30);
        // The query retention runs for every batch.
        var sql = whispers
            ? db.DirectMessages.Where(message => message.SentAt < cutoff).OrderBy(message => message.SentAt).Take(500).ToQueryString()
            : db.Messages.Where(message => message.SentAt < cutoff).OrderBy(message => message.SentAt).Take(500).ToQueryString();
        // ToQueryString declares its parameters as comments and SET lines
        // SQLite does not know: only the statement itself is explained.
        var statement = sql[sql.IndexOf("SELECT", StringComparison.Ordinal)..]
            .Replace("@cutoff", "0", StringComparison.Ordinal)
            .Replace("@p", "500", StringComparison.Ordinal);

        var connection = db.Database.GetDbConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + statement;
        var plan = new List<string>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                plan.Add(reader.GetString(3));
            }
        }

        // Without the index this was a scan of the whole table plus a sort,
        // under the write lock, once per batch.
        Assert.Contains(plan, step => step.Contains(index, StringComparison.Ordinal));
        Assert.DoesNotContain(plan, step => step.Contains("TEMP B-TREE", StringComparison.Ordinal));
    }
}

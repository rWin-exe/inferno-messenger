using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// The whisper list shows each conversation's newest message (preview and
/// order). Writes that overlap must not leave an older message there, and
/// unread counts stop at a cap instead of walking the whole backlog.
/// </summary>
public sealed class ConversationSummaryTests : IDisposable
{
    private readonly WriteGate _gate = new();
    private readonly SqliteTestFactory _factory;
    private readonly string _dataDirectory = Path.Combine(
        Path.GetTempPath(),
        $"inferno-summary-test-{Guid.NewGuid():N}");
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();

    public ConversationSummaryTests()
    {
        _factory = new SqliteTestFactory(_gate);
        using var db = _factory.CreateDbContext();
        db.Users.AddRange(CreateUser(_a, "alpha"), CreateUser(_b, "bravo"));
        db.SaveChanges();
    }

    [Fact]
    public async Task An_older_whisper_saved_after_a_newer_one_does_not_become_the_preview()
    {
        var service = CreateWhisperService();
        var conversation = (await service.GetOrCreateAsync(_a, _b, CancellationToken.None)).Conversation;

        _gate.Arm();
        var older = service.SendEnvelopeAsync(_a, conversation.Id, TestEnvelopes.For(_a), null, CancellationToken.None);
        await _gate.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        var newer = await service.SendEnvelopeAsync(_b, conversation.Id, TestEnvelopes.For(_b), null, CancellationToken.None);
        _gate.Release();
        await older;

        var summary = await SummaryAsync(service);
        Assert.Equal(newer.Message.Id, summary.LastMessage?.Id);
        Assert.Equal(await NewestSentAtAsync(conversation.Id), summary.LastMessageAt);
    }

    [Fact]
    public async Task Deleting_the_former_newest_whisper_keeps_a_newer_one_as_preview()
    {
        var service = CreateWhisperService();
        var conversation = (await service.GetOrCreateAsync(_a, _b, CancellationToken.None)).Conversation;
        await service.SendEnvelopeAsync(_a, conversation.Id, TestEnvelopes.For(_a), null, CancellationToken.None);
        var doomed = await service.SendEnvelopeAsync(_a, conversation.Id, TestEnvelopes.For(_a), null, CancellationToken.None);

        _gate.Arm();
        var delete = service.DeleteAsync(_a, doomed.Message.Id, CancellationToken.None);
        await _gate.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        var fresh = await service.SendEnvelopeAsync(_b, conversation.Id, TestEnvelopes.For(_b), null, CancellationToken.None);
        _gate.Release();
        await delete;

        var summary = await SummaryAsync(service);
        Assert.Equal(fresh.Message.Id, summary.LastMessage?.Id);
        Assert.Equal(await NewestSentAtAsync(conversation.Id), summary.LastMessageAt);
    }

    [Fact]
    public async Task Deleting_the_newest_whisper_falls_back_to_the_one_before()
    {
        var service = CreateWhisperService();
        var conversation = (await service.GetOrCreateAsync(_a, _b, CancellationToken.None)).Conversation;
        var first = await service.SendEnvelopeAsync(_a, conversation.Id, TestEnvelopes.For(_a), null, CancellationToken.None);
        var second = await service.SendEnvelopeAsync(_a, conversation.Id, TestEnvelopes.For(_a), null, CancellationToken.None);

        await service.DeleteAsync(_a, second.Message.Id, CancellationToken.None);
        var summary = await SummaryAsync(service);
        Assert.Equal(first.Message.Id, summary.LastMessage?.Id);
        Assert.Equal(first.Message.SentAt, summary.LastMessageAt);

        await service.DeleteAsync(_a, first.Message.Id, CancellationToken.None);
        summary = await SummaryAsync(service);
        Assert.Null(summary.LastMessage);
        Assert.Null(summary.LastMessageAt);
    }

    [Fact]
    public async Task A_whisper_sent_while_the_retention_runs_stays_the_preview()
    {
        var now = DateTimeOffset.UtcNow;
        var conversationId = Guid.NewGuid();
        var expired = Guid.NewGuid();
        await using (var db = _factory.CreateDbContext())
        {
            var (low, high) = _a.CompareTo(_b) < 0 ? (_a, _b) : (_b, _a);
            db.DirectConversations.Add(new DirectConversation
            {
                Id = conversationId,
                UserLowId = low,
                UserHighId = high,
                CreatedAt = now.AddDays(-40),
                LastMessageAt = now.AddDays(-30),
                LastMessageId = expired
            });
            db.DirectMessages.Add(new DirectMessage
            {
                Id = expired,
                ConversationId = conversationId,
                AuthorId = _a,
                EncryptedContent = TestEnvelopes.For(_a),
                SentAt = now.AddDays(-30)
            });
            await db.SaveChangesAsync();
        }

        var options = new InfernoOptions
        {
            DataDirectory = _dataDirectory,
            Retention = new RetentionOptions { WhisperDays = 14 }
        };
        var retention = new RetentionService(
            _factory,
            options,
            TimeProvider.System,
            new AttachmentService(_factory, options, TimeProvider.System, NullLogger<AttachmentService>.Instance),
            new ServerJobStatus(TimeProvider.System),
            NullLogger<RetentionService>.Instance);
        var service = CreateWhisperService();

        // Let the expired message go, then hold the retention before it
        // rewrites the summary, and send a whisper in between.
        _gate.Arm(skip: 1);
        var sweep = retention.SweepAsync(CancellationToken.None);
        await _gate.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        var fresh = await service.SendEnvelopeAsync(_b, conversationId, TestEnvelopes.For(_b), null, CancellationToken.None);
        _gate.Release();
        await sweep;

        var summary = await SummaryAsync(service);
        Assert.Equal(fresh.Message.Id, summary.LastMessage?.Id);
        Assert.Equal(await NewestSentAtAsync(conversationId), summary.LastMessageAt);
    }

    [Fact]
    public async Task Whisper_unread_counts_stop_at_the_cap()
    {
        var service = CreateWhisperService();
        var conversation = (await service.GetOrCreateAsync(_a, _b, CancellationToken.None)).Conversation;
        await service.GetConversationsAsync(_b, CancellationToken.None);
        await AddWhispersAsync(conversation.Id, _a, UnreadCounts.Cap + 25);
        await service.SendEnvelopeAsync(_b, conversation.Id, TestEnvelopes.For(_b), null, CancellationToken.None);

        var list = await service.GetConversationsAsync(_b, CancellationToken.None);
        Assert.Equal(UnreadCounts.Cap, Assert.Single(list).UnreadCount);
        Assert.Equal(1, Assert.Single(await service.GetConversationsAsync(_a, CancellationToken.None)).UnreadCount);
    }

    [Fact]
    public async Task Room_unread_counts_stop_at_the_cap_but_name_the_newest_unread_message()
    {
        var channelId = Guid.NewGuid();
        var createdAt = DateTimeOffset.UtcNow.AddMinutes(-30);
        await using (var db = _factory.CreateDbContext())
        {
            db.Channels.Add(new Channel
            {
                Id = channelId,
                Name = "lobby",
                Position = 0,
                IsDefault = true,
                CreatedAt = createdAt
            });
            await db.SaveChangesAsync();
        }

        var channels = new ChannelService(
            _factory,
            new PresenceService(),
            TimeProvider.System,
            NullLogger<ChannelService>.Instance);
        await channels.GetAllAsync(_b, CancellationToken.None);

        var newest = DateTimeOffset.UtcNow;
        await using (var db = _factory.CreateDbContext())
        {
            for (var index = 0; index < UnreadCounts.Cap + 40; index++)
            {
                db.Messages.Add(new Message
                {
                    Id = Guid.NewGuid(),
                    ChannelId = channelId,
                    AuthorId = _a,
                    Content = $"Nachricht {index}",
                    SentAt = newest.AddSeconds(index - UnreadCounts.Cap - 40)
                });
            }

            // The member's own messages are never unread, also not the newest.
            db.Messages.Add(new Message
            {
                Id = Guid.NewGuid(),
                ChannelId = channelId,
                AuthorId = _b,
                Content = "eigene",
                SentAt = newest
            });
            await db.SaveChangesAsync();
        }

        var room = Assert.Single(await channels.GetAllAsync(_b, CancellationToken.None));
        Assert.Equal(UnreadCounts.Cap, room.UnreadCount);
        Assert.Equal(newest.AddSeconds(-1), room.NewestUnreadAt);

        var author = Assert.Single(await channels.GetAllAsync(_a, CancellationToken.None));
        Assert.Equal(1, author.UnreadCount);
        Assert.Equal(newest, author.NewestUnreadAt);
    }

    [Fact]
    public void Capped_counts_are_shown_as_ninety_nine_plus()
    {
        Assert.Equal("0", UnreadCounts.Format(0));
        Assert.Equal("99", UnreadCounts.Format(UnreadCounts.Cap - 1));
        Assert.Equal("99+", UnreadCounts.Format(UnreadCounts.Cap));
        Assert.Equal("99+", UnreadCounts.Format(UnreadCounts.Cap + 300));
    }

    private async Task<WhisperConversationDto> SummaryAsync(WhisperService service) =>
        Assert.Single(await service.GetConversationsAsync(_a, CancellationToken.None));

    private async Task<DateTimeOffset?> NewestSentAtAsync(Guid conversationId)
    {
        await using var db = _factory.CreateDbContext();
        return await db.DirectMessages
            .Where(message => message.ConversationId == conversationId)
            .OrderByDescending(message => message.SentAt)
            .Select(message => (DateTimeOffset?)message.SentAt)
            .FirstOrDefaultAsync();
    }

    private async Task AddWhispersAsync(Guid conversationId, Guid authorId, int count)
    {
        var start = DateTimeOffset.UtcNow;
        await using var db = _factory.CreateDbContext();
        for (var index = 0; index < count; index++)
        {
            db.DirectMessages.Add(new DirectMessage
            {
                Id = Guid.NewGuid(),
                ConversationId = conversationId,
                AuthorId = authorId,
                EncryptedContent = TestEnvelopes.For(authorId),
                SentAt = start.AddMilliseconds(index)
            });
        }

        await db.SaveChangesAsync();
    }

    private WhisperService CreateWhisperService() => new(
        _factory,
        new PresenceService(),
        TimeProvider.System,
        NullLogger<WhisperService>.Instance);

    private static User CreateUser(Guid id, string username) => new()
    {
        Id = id,
        Username = username,
        DisplayName = char.ToUpperInvariant(username[0]) + username[1..],
        PasswordHash = "not-used",
        Role = InfernoRoles.Member,
        Accent = "#F2A65A",
        Status = string.Empty,
        CreatedAt = DateTimeOffset.UtcNow.AddHours(-1),
        LastSeenAt = DateTimeOffset.UtcNow
    };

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
}

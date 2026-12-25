using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// The sweep of disappearing messages: whatever's time is up goes, in
/// batches, with its reactions and attachments (rows and files); the rest
/// stays, and the whisper list points at the newest message left.
/// </summary>
public sealed class DisappearingMessageSweeperTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private readonly SqliteTestFactory _factory = new();
    private readonly string _dataDirectory = Path.Combine(Path.GetTempPath(), $"inferno-sweep-test-{Guid.NewGuid():N}");
    private readonly Guid _alice = Guid.NewGuid();
    private readonly Guid _bob = Guid.NewGuid();
    private readonly Guid _room = Guid.NewGuid();
    private readonly Guid _whisper = Guid.NewGuid();

    public DisappearingMessageSweeperTests()
    {
        Directory.CreateDirectory(Path.Combine(_dataDirectory, "attachments"));
        using var db = _factory.CreateDbContext();
        db.Users.AddRange(CreateUser(_alice, "alice"), CreateUser(_bob, "bob"));
        db.Channels.Add(new Channel { Id = _room, Name = "bunker", IsPrivate = true, OwnerId = _alice, CreatedAt = Now.AddDays(-1) });
        db.DirectConversations.Add(new DirectConversation
        {
            Id = _whisper,
            UserLowId = _alice < _bob ? _alice : _bob,
            UserHighId = _alice < _bob ? _bob : _alice,
            CreatedAt = Now.AddDays(-1)
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task Everything_Whose_Time_Is_Up_Goes_In_Batches_And_The_Rest_Stays()
    {
        var expired = DisappearingMessageSweeper.BatchSize * 2 + 7;
        var keptRoomMessage = Guid.NewGuid();
        var keptWhisper = Guid.NewGuid();
        var laterWhisper = Guid.NewGuid();
        var doomedFiles = new List<string>();
        await using (var db = _factory.CreateDbContext())
        {
            for (var index = 0; index < expired; index++)
            {
                var sentAt = Now.AddMinutes(-10).AddMilliseconds(index);
                var roomMessage = RoomMessage(Guid.NewGuid(), sentAt, sentAt.AddMinutes(5));
                var whisper = Whisper(Guid.NewGuid(), sentAt, sentAt.AddMinutes(5));
                db.Messages.Add(roomMessage);
                db.DirectMessages.Add(whisper);
                if (index % 100 == 0)
                {
                    db.MessageReactions.Add(Reaction(roomMessage.Id, isWhisper: false));
                    db.MessageReactions.Add(Reaction(whisper.Id, isWhisper: true));
                    db.Attachments.Add(AttachmentOf(roomMessage.Id, null, doomedFiles));
                    db.Attachments.Add(AttachmentOf(null, whisper.Id, doomedFiles));
                }
            }

            // Sent before the timer, and sent under a longer one.
            db.Messages.Add(RoomMessage(keptRoomMessage, Now.AddHours(-2), null));
            db.DirectMessages.Add(Whisper(keptWhisper, Now.AddHours(-2), null));
            db.DirectMessages.Add(Whisper(laterWhisper, Now.AddHours(-3), Now.AddHours(1)));
            db.MessageReactions.Add(Reaction(keptWhisper, isWhisper: true));
            db.MessageReactions.Add(Reaction(keptRoomMessage, isWhisper: false));
            var keptFiles = new List<string>();
            db.Attachments.Add(AttachmentOf(keptRoomMessage, null, keptFiles));
            await db.SaveChangesAsync();

            // The summary points at the newest whisper, which is about to go.
            var newest = await db.DirectMessages.OrderByDescending(message => message.SentAt).FirstAsync();
            await db.DirectConversations.Where(conversation => conversation.Id == _whisper)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(conversation => conversation.LastMessageId, (Guid?)newest.Id)
                    .SetProperty(conversation => conversation.LastMessageAt, (DateTimeOffset?)newest.SentAt));
            doomedFiles.ForEach(name => Assert.True(File.Exists(PathOf(name))));
            keptFiles.ForEach(name => Assert.True(File.Exists(PathOf(name))));
        }

        var removed = await Sweeper().DeleteExpiredAsync(Now, CancellationToken.None);

        Assert.Equal(expired * 2, removed);
        await using var verify = _factory.CreateDbContext();
        Assert.Equal([keptRoomMessage], await verify.Messages.Select(message => message.Id).ToListAsync());
        Assert.Equal(
            new[] { keptWhisper, laterWhisper }.Order(),
            (await verify.DirectMessages.Select(message => message.Id).ToListAsync()).Order());
        Assert.Equal(
            new[] { keptRoomMessage, keptWhisper }.Order(),
            (await verify.MessageReactions.Select(reaction => reaction.MessageId).ToListAsync()).Order());
        Assert.Equal([keptRoomMessage], await verify.Attachments.Select(attachment => attachment.MessageId!.Value).ToListAsync());
        Assert.All(doomedFiles, name => Assert.False(File.Exists(PathOf(name))));
        Assert.True(File.Exists(PathOf((await verify.Attachments.SingleAsync()).StorageName)));

        var conversation = await verify.DirectConversations.SingleAsync();
        Assert.Equal(keptWhisper, conversation.LastMessageId);
        Assert.Equal(Now.AddHours(-2), conversation.LastMessageAt);
    }

    [Fact]
    public async Task A_Message_Goes_When_Its_Time_Has_Come_Not_Before()
    {
        var due = Guid.NewGuid();
        var notYet = Guid.NewGuid();
        await using (var db = _factory.CreateDbContext())
        {
            db.DirectMessages.Add(Whisper(due, Now.AddMinutes(-5), Now));
            db.DirectMessages.Add(Whisper(notYet, Now.AddMinutes(-5), Now.AddTicks(1)));
            await db.SaveChangesAsync();
        }

        Assert.Equal(1, await Sweeper().DeleteExpiredAsync(Now, CancellationToken.None));
        Assert.Equal(0, await Sweeper().DeleteExpiredAsync(Now, CancellationToken.None));

        await using var verify = _factory.CreateDbContext();
        Assert.Equal([notYet], await verify.DirectMessages.Select(message => message.Id).ToListAsync());
        var conversation = await verify.DirectConversations.SingleAsync();
        Assert.Equal(notYet, conversation.LastMessageId);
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

    private DisappearingMessageSweeper Sweeper()
    {
        var clock = new TestClock(Now);
        var options = new InfernoOptions { DataDirectory = _dataDirectory };
        return new DisappearingMessageSweeper(
            _factory,
            new AttachmentService(_factory, options, clock, NullLogger<AttachmentService>.Instance),
            new SenderKeyService(_factory, clock, NullLogger<SenderKeyService>.Instance),
            new VaultService(_factory, clock, NullLogger<VaultService>.Instance),
            clock,
            new ServerJobStatus(clock),
            NullLogger<DisappearingMessageSweeper>.Instance);
    }

    private string PathOf(string storageName) => Path.Combine(_dataDirectory, "attachments", storageName);

    private Message RoomMessage(Guid id, DateTimeOffset sentAt, DateTimeOffset? expiresAt) => new()
    {
        Id = id,
        ChannelId = _room,
        AuthorId = _alice,
        Content = string.Empty,
        EncryptedContent = "envelope",
        SenderKeyId = Guid.NewGuid(),
        SentAt = sentAt,
        ExpiresAt = expiresAt
    };

    private DirectMessage Whisper(Guid id, DateTimeOffset sentAt, DateTimeOffset? expiresAt) => new()
    {
        Id = id,
        ConversationId = _whisper,
        AuthorId = _alice,
        EncryptedContent = "envelope",
        SenderKeyId = Guid.NewGuid(),
        SentAt = sentAt,
        ExpiresAt = expiresAt
    };

    private MessageReaction Reaction(Guid messageId, bool isWhisper) => new()
    {
        MessageId = messageId,
        IsWhisper = isWhisper,
        UserId = _bob,
        EncryptedContent = "envelope",
        SenderKeyId = Guid.NewGuid(),
        CreatedAt = Now
    };

    /// <summary>An attachment row with a file on disk; its storage name goes into <paramref name="files"/>.</summary>
    private Attachment AttachmentOf(Guid? messageId, Guid? directMessageId, List<string> files)
    {
        var storageName = Guid.NewGuid().ToString("N") + ".bin";
        File.WriteAllBytes(PathOf(storageName), [1, 2, 3]);
        files.Add(storageName);
        return new Attachment
        {
            Id = Guid.NewGuid(),
            UploaderId = _alice,
            MessageId = messageId,
            DirectMessageId = directMessageId,
            FileName = "attachment.bin",
            ContentType = "application/octet-stream",
            StorageName = storageName,
            Size = 3,
            Sha256 = new string('0', 64),
            CreatedAt = Now
        };
    }

    private static User CreateUser(Guid id, string username) => new()
    {
        Id = id,
        Username = username,
        DisplayName = username,
        PasswordHash = "not-used",
        Role = InfernoRoles.Member,
        Accent = "#F2A65A",
        CreatedAt = Now,
        LastSeenAt = Now
    };
}

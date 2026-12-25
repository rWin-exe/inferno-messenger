using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Tests;

public sealed class ReactionUpdateViewTests
{
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    [Fact]
    public void Another_members_toggle_keeps_my_own_reaction_flag()
    {
        // Alice toggled 👍; the list says what Alice reacted with.
        var update = new ReactionUpdateDto(
            Guid.NewGuid(),
            false,
            [new ReactionDto("👍", 2, true), new ReactionDto("🔥", 1, false)],
            Alice,
            "👍");

        var forBob = update.ForViewer(Bob, viewerEmoji: "🔥");

        Assert.False(forBob.Single(reaction => reaction.Emoji == "👍").ReactedByMe);
        Assert.True(forBob.Single(reaction => reaction.Emoji == "🔥").ReactedByMe);
        Assert.Equal(2, forBob.Single(reaction => reaction.Emoji == "👍").Count);
    }

    [Fact]
    public void My_own_toggle_is_applied_as_sent()
    {
        var update = new ReactionUpdateDto(Guid.NewGuid(), true, [new ReactionDto("👀", 1, true)], Alice, "👀");

        Assert.Same(update.Reactions, update.ForViewer(Alice, viewerEmoji: null));
    }
}

public sealed class MessageFeatureTests : IDisposable
{
    private readonly SqliteTestFactory _factory = new();
    private readonly string _dataDirectory = Path.Combine(
        Path.GetTempPath(),
        $"inferno-feature-test-{Guid.NewGuid():N}");
    private readonly Guid _author = Guid.NewGuid();
    private readonly Guid _peer = Guid.NewGuid();
    private readonly Guid _channel = Guid.NewGuid();

    public MessageFeatureTests()
    {
        Directory.CreateDirectory(_dataDirectory);
        using var db = _factory.CreateDbContext();
        db.Users.AddRange(CreateUser(_author, "author"), CreateUser(_peer, "peer"));
        db.Channels.Add(new Channel
        {
            Id = _channel,
            Name = "lobby",
            Topic = "Test",
            Position = 0,
            IsDefault = true,
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task Message_Can_Reference_Parent_And_Multiple_Attachments()
    {
        var attachments = CreateAttachmentService();
        var first = await UploadAsync(attachments, "eins.txt", "eins");
        var second = await UploadAsync(attachments, "zwei.txt", "zwei");
        var chats = new ChatService(
            _factory,
            TimeProvider.System,
            NullLogger<ChatService>.Instance,
            attachments);

        var parent = await chats.SendAsync(
            _author,
            _channel,
            "Eltern",
            "parent",
            CancellationToken.None);
        var reply = await chats.SendWithAttachmentsAsync(
            _author,
            _channel,
            "Antwort",
            "reply",
            [first.Id, second.Id],
            null,
            parent.Message.Id,
            CancellationToken.None);

        Assert.Equal(parent.Message.Id, reply.Message.ReplyToMessageId);
        Assert.Equal(2, reply.Message.Attachments!.Count);
        var page = await chats.GetHistoryAsync(_author, _channel, null, 50, CancellationToken.None);
        var loadedReply = Assert.Single(page.Messages, message => message.Id == reply.Message.Id);
        Assert.Equal(parent.Message.Id, loadedReply.ReplyToMessageId);
        Assert.Equal(2, loadedReply.Attachments!.Count);
    }

    [Fact]
    public async Task Reactions_Are_Toggled_And_Returned_In_History()
    {
        var chats = new ChatService(
            _factory,
            TimeProvider.System,
            NullLogger<ChatService>.Instance);
        var delivery = await chats.SendAsync(
            _author,
            _channel,
            "Reagierbar",
            "reaction",
            CancellationToken.None);

        var added = await chats.ToggleReactionAsync(
            _peer,
            delivery.Message.Id,
            "🔥",
            CancellationToken.None);
        var reaction = Assert.Single(added.Reactions);
        Assert.Equal("🔥", reaction.Emoji);
        Assert.Equal(1, reaction.Count);
        Assert.True(reaction.ReactedByMe);

        var viewerReaction = await chats.ToggleReactionAsync(
            _author,
            delivery.Message.Id,
            "❤️",
            CancellationToken.None);
        Assert.Equal(2, viewerReaction.Reactions.Count);

        var page = await chats.GetHistoryAsync(_peer, _channel, null, 50, CancellationToken.None);
        Assert.Equal(2, page.Messages[0].Reactions!.Count);

        var removed = await chats.ToggleReactionAsync(
            _peer,
            delivery.Message.Id,
            "🔥",
            CancellationToken.None);
        Assert.DoesNotContain(removed.Reactions, item => item.Emoji == "🔥");

        await chats.DeleteAsync(_author, delivery.Message.Id, CancellationToken.None);
        using var db = _factory.CreateDbContext();
        Assert.False(await db.MessageReactions.AnyAsync(item => item.MessageId == delivery.Message.Id));
    }

    [Fact]
    public async Task Reaction_From_Same_User_Replaces_Existing_Reaction()
    {
        var chats = new ChatService(
            _factory,
            TimeProvider.System,
            NullLogger<ChatService>.Instance);
        var delivery = await chats.SendAsync(
            _author,
            _channel,
            "Eine Reaktion pro Person",
            "single-reaction",
            CancellationToken.None);

        var first = await chats.ToggleReactionAsync(
            _peer,
            delivery.Message.Id,
            "🔥",
            CancellationToken.None);
        Assert.Single(first.Reactions);

        var switched = await chats.ToggleReactionAsync(
            _peer,
            delivery.Message.Id,
            "❤️",
            CancellationToken.None);
        var reaction = Assert.Single(switched.Reactions);
        Assert.Equal("❤️", reaction.Emoji);
        Assert.Equal(1, reaction.Count);
        Assert.True(reaction.ReactedByMe);

        using (var db = _factory.CreateDbContext())
        {
            var stored = await db.MessageReactions
                .Where(item => item.MessageId == delivery.Message.Id && item.UserId == _peer)
                .ToListAsync();
            var row = Assert.Single(stored);
            Assert.Equal("❤️", row.Emoji);
        }

        var removed = await chats.ToggleReactionAsync(
            _peer,
            delivery.Message.Id,
            "❤️",
            CancellationToken.None);
        Assert.Empty(removed.Reactions);
    }

    [Fact]
    public async Task Muted_User_Cannot_Edit_Room_Messages()
    {
        var chats = new ChatService(_factory, TimeProvider.System, NullLogger<ChatService>.Instance);
        var roomMessage = await chats.SendAsync(_author, _channel, "vorher", "mute-room", CancellationToken.None);

        await SetUserAsync(_author, user => user.MutedUntil = DateTimeOffset.UtcNow.AddHours(1));

        var roomError = await Assert.ThrowsAsync<ChatException>(() =>
            chats.EditAsync(_author, roomMessage.Message.Id, "trotzdem", CancellationToken.None));
        Assert.Equal("muted", roomError.Code);
    }

    [Fact]
    public async Task Moderator_Cannot_Rewrite_Admin_Room_Messages()
    {
        var chats = new ChatService(_factory, TimeProvider.System, NullLogger<ChatService>.Instance);
        await SetUserAsync(_author, user => user.Role = InfernoRoles.Moderator);
        await SetUserAsync(_peer, user => user.Role = InfernoRoles.Admin);

        var adminRoomMessage = await chats.SendAsync(_peer, _channel, "Ansage", "mod-room", CancellationToken.None);

        await Assert.ThrowsAsync<ChatException>(() =>
            chats.EditAsync(_author, adminRoomMessage.Message.Id, "gefälscht", CancellationToken.None));
        await Assert.ThrowsAsync<ChatException>(() =>
            chats.DeleteAsync(_author, adminRoomMessage.Message.Id, CancellationToken.None));

        // Moderators keep their powers over members' room messages.
        await SetUserAsync(_peer, user => user.Role = InfernoRoles.Member);
        var memberMessage = await chats.SendAsync(_peer, _channel, "Spam", "mod-member", CancellationToken.None);
        var edited = await chats.EditAsync(_author, memberMessage.Message.Id, "[entfernt]", CancellationToken.None);
        Assert.Equal("[entfernt]", edited.Message.Content);
        await chats.DeleteAsync(_author, memberMessage.Message.Id, CancellationToken.None);
    }

    private async Task SetUserAsync(Guid userId, Action<User> update)
    {
        await using var db = _factory.CreateDbContext();
        var user = await db.Users.SingleAsync(item => item.Id == userId);
        update(user);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Search_Ignores_Case_Of_Umlauts()
    {
        var chats = new ChatService(_factory, TimeProvider.System, NullLogger<ChatService>.Instance);
        await chats.SendAsync(_author, _channel, "ÜBER den Wolken", "umlaut-room", CancellationToken.None);
        await chats.SendAsync(_author, _channel, "Größe zählt nicht", "umlaut-room-2", CancellationToken.None);

        Assert.Single(await chats.SearchAsync(_peer, _channel, "über", 10, CancellationToken.None));
        Assert.Single(await chats.SearchAsync(_peer, _channel, "GRÖßE", 10, CancellationToken.None));
    }

    [Fact]
    public async Task Concurrent_Reaction_Toggles_Do_Not_Fail()
    {
        var chats = new ChatService(_factory, TimeProvider.System, NullLogger<ChatService>.Instance);
        var message = await chats.SendAsync(_author, _channel, "Doppelklick", "double-click", CancellationToken.None);

        // A double click sends the same toggle twice at once.
        var toggles = Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
            chats.ToggleReactionAsync(_peer, message.Message.Id, "🔥", CancellationToken.None)));
        await Task.WhenAll(toggles);

        await using var db = _factory.CreateDbContext();
        Assert.True(await db.MessageReactions.CountAsync(item => item.MessageId == message.Message.Id) <= 1);
    }

    [Fact]
    public async Task Whisper_Reply_And_Sealed_Reaction_Are_Available()
    {
        var whispers = new WhisperService(
            _factory,
            new PresenceService(),
            TimeProvider.System,
            NullLogger<WhisperService>.Instance);
        var conversation = (await whispers.GetOrCreateAsync(
            _author,
            _peer,
            CancellationToken.None)).Conversation;
        var parent = await whispers.SendEnvelopeAsync(
            _author,
            conversation.Id,
            TestEnvelopes.For(_author),
            "whisper-parent",
            CancellationToken.None);
        var reply = await whispers.SendWithAttachmentsAsync(
            _author,
            conversation.Id,
            null,
            "whisper-reply",
            null,
            TestEnvelopes.For(_author),
            parent.Message.Id,
            CancellationToken.None);

        Assert.Equal(parent.Message.Id, reply.Message.ReplyToMessageId);

        // A reaction in a whisper is an envelope: the server keeps who
        // reacted, not with what.
        var envelope = TestEnvelopes.For(_peer);
        var update = await whispers.SetEncryptedReactionAsync(
            _peer,
            parent.Message.Id,
            envelope,
            CancellationToken.None);
        Assert.Equal(_author, update.OtherUserId);
        Assert.Equal((parent.Message.Id, true, _peer, envelope), (update.Update.MessageId, update.Update.IsWhisper, update.Update.UserId, update.Update.EncryptedContent));

        var page = await whispers.GetMessagesAsync(
            _peer,
            conversation.Id,
            null,
            50,
            CancellationToken.None);
        var loadedParent = Assert.Single(page.Messages, message => message.Id == parent.Message.Id);
        Assert.Empty(loadedParent.Reactions ?? []);
        var sealedReaction = Assert.Single(loadedParent.EncryptedReactions!);
        Assert.Equal((_peer, envelope), (sealedReaction.UserId, sealedReaction.EncryptedContent));

        // Taken back: nothing is left.
        await whispers.SetEncryptedReactionAsync(_peer, parent.Message.Id, null, CancellationToken.None);
        page = await whispers.GetMessagesAsync(_peer, conversation.Id, null, 50, CancellationToken.None);
        Assert.Null(Assert.Single(page.Messages, message => message.Id == parent.Message.Id).EncryptedReactions);

        // An envelope in someone else's name is refused.
        var forged = await Assert.ThrowsAsync<ChatException>(() =>
            whispers.SetEncryptedReactionAsync(_peer, parent.Message.Id, TestEnvelopes.For(_author), CancellationToken.None));
        Assert.Equal("encrypted_content_invalid", forged.Code);
    }

    [Fact]
    public async Task Whisper_History_Honours_The_Configured_Page_Size()
    {
        var limits = new InfernoLimits { MessagePageSize = 3 };
        var whispers = new WhisperService(
            _factory,
            new PresenceService(limits),
            TimeProvider.System,
            NullLogger<WhisperService>.Instance,
            limits: limits);
        var conversation = (await whispers.GetOrCreateAsync(
            _author,
            _peer,
            CancellationToken.None)).Conversation;

        for (var index = 0; index < 5; index++)
        {
            await whispers.SendEnvelopeAsync(
                _author,
                conversation.Id,
                TestEnvelopes.For(_author),
                $"whisper-page-{index}",
                CancellationToken.None);
        }

        var page = await whispers.GetMessagesAsync(
            _peer,
            conversation.Id,
            null,
            100,
            CancellationToken.None);

        Assert.Equal(3, page.Messages.Count);
        Assert.True(page.HasMore);
    }

    [Fact]
    public async Task Read_State_Is_Persisted_And_Unread_Count_Is_Synchronized()
    {
        var chats = new ChatService(
            _factory,
            TimeProvider.System,
            NullLogger<ChatService>.Instance);
        var first = await chats.SendAsync(
            _author,
            _channel,
            "Erste",
            "read-first",
            CancellationToken.None);
        var readStates = new ReadStateService(_factory, TimeProvider.System);
        var state = (await readStates.MarkReadAsync(
            _peer,
            _channel,
            false,
            readUpTo: null,
            CancellationToken.None)).State;
        Assert.Equal(_channel, state.TargetId);

        await chats.SendAsync(
            _author,
            _channel,
            "Zweite",
            "read-second",
            CancellationToken.None);

        var channels = new ChannelService(
            _factory,
            new PresenceService(),
            TimeProvider.System,
            NullLogger<ChannelService>.Instance);
        var channel = Assert.Single(await channels.GetAllAsync(_peer, CancellationToken.None));
        Assert.Equal(1, channel.UnreadCount);
        Assert.NotNull(channel.LastReadAt);

        var reread = (await readStates.MarkReadAsync(
            _peer,
            _channel,
            false,
            readUpTo: null,
            CancellationToken.None)).State;
        Assert.True(reread.LastReadAt >= state.LastReadAt);
        var refreshed = Assert.Single(await channels.GetAllAsync(_peer, CancellationToken.None));
        Assert.Equal(0, refreshed.UnreadCount);
    }

    [Fact]
    public async Task A_Read_Watermark_Leaves_Later_Messages_Unread()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-20T10:00:00Z"));
        var chats = new ChatService(_factory, clock, NullLogger<ChatService>.Instance);
        var shown = await chats.SendAsync(_author, _channel, "gesehen", "wm-1", CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(30));
        await chats.SendAsync(_author, _channel, "danach", "wm-2", CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(30));

        // The push arrives late (the device was offline): it still covers
        // only the message the device had shown.
        var readStates = new ReadStateService(_factory, clock);
        var update = await readStates.MarkReadAsync(_peer, _channel, false, shown.Message.SentAt, CancellationToken.None);

        Assert.True(update.Advanced);
        Assert.Equal(shown.Message.SentAt, update.State.LastReadAt);
        var channels = new ChannelService(_factory, new PresenceService(), clock, NullLogger<ChannelService>.Instance);
        Assert.Equal(1, Assert.Single(await channels.GetAllAsync(_peer, CancellationToken.None)).UnreadCount);
    }

    [Fact]
    public async Task A_Read_Watermark_Never_Moves_Back_Or_Into_The_Future()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-20T10:00:00Z"));
        var readStates = new ReadStateService(_factory, clock);

        // A client clock running ahead is clamped to the server's clock.
        var ahead = await readStates.MarkReadAsync(_peer, _channel, false, clock.Now.AddHours(1), CancellationToken.None);
        Assert.Equal(clock.Now, ahead.State.LastReadAt);

        // An older push (another device, or one that overtook a newer one)
        // does not undo the newer read; the caller learns the stored value.
        var older = await readStates.MarkReadAsync(_peer, _channel, false, clock.Now.AddMinutes(-5), CancellationToken.None);
        Assert.False(older.Advanced);
        Assert.Equal(clock.Now, older.State.LastReadAt);

        clock.Advance(TimeSpan.FromMinutes(1));
        var newer = await readStates.MarkReadAsync(_peer, _channel, false, clock.Now.AddSeconds(-1), CancellationToken.None);
        Assert.True(newer.Advanced);
        Assert.Equal(clock.Now.AddSeconds(-1), newer.State.LastReadAt);
    }

    [Fact]
    public async Task Concurrent_Read_Pushes_Keep_The_Newest_Watermark()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-20T10:00:00Z"));
        var readStates = new ReadStateService(_factory, clock);
        var watermarks = Enumerable.Range(0, 24)
            .Select(index => clock.Now.AddSeconds(-index))
            .ToArray();

        await Task.WhenAll(watermarks.Select(watermark => Task.Run(() =>
            readStates.MarkReadAsync(_peer, _channel, false, watermark, CancellationToken.None))));

        var stored = await readStates.MarkReadAsync(_peer, _channel, false, DateTimeOffset.MinValue, CancellationToken.None);
        Assert.Equal(clock.Now, stored.State.LastReadAt);
    }

    [Fact]
    public async Task Marking_Many_Conversations_Skips_What_The_User_Cannot_Access()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-20T10:00:00Z"));
        var privateRoom = Guid.NewGuid();
        await using (var db = _factory.CreateDbContext())
        {
            db.Channels.Add(new Channel
            {
                Id = privateRoom,
                Name = "hidden",
                Topic = string.Empty,
                Position = 1,
                IsPrivate = true,
                OwnerId = _author,
                CreatedAt = clock.Now.AddDays(-1)
            });
            await db.SaveChangesAsync();
        }

        var readStates = new ReadStateService(_factory, clock);
        var updates = await readStates.MarkManyAsync(
            _peer,
            [
                new ReadMarkDto(_channel, false, clock.Now.AddMinutes(-2)),
                // A newer entry for the same room wins.
                new ReadMarkDto(_channel, false, clock.Now.AddMinutes(-1)),
                // Not a member: skipped, not an error for the whole batch.
                new ReadMarkDto(privateRoom, false, null),
                new ReadMarkDto(Guid.NewGuid(), true, null)
            ],
            CancellationToken.None);

        var update = Assert.Single(updates);
        Assert.Equal(_channel, update.State.TargetId);
        Assert.Equal(clock.Now.AddMinutes(-1), update.State.LastReadAt);
        await using var check = _factory.CreateDbContext();
        Assert.False(await check.ReadStates.AnyAsync(state => state.TargetId == privateRoom));
    }

    [Fact]
    public async Task Whisper_Unread_Count_Uses_Synced_Read_State()
    {
        var whispers = new WhisperService(
            _factory,
            new PresenceService(),
            TimeProvider.System,
            NullLogger<WhisperService>.Instance);
        var conversation = (await whispers.GetOrCreateAsync(
            _author,
            _peer,
            CancellationToken.None)).Conversation;
        var readStates = new ReadStateService(_factory, TimeProvider.System);
        await readStates.MarkReadAsync(
            _peer,
            conversation.Id,
            true,
            readUpTo: null,
            CancellationToken.None);
        await whispers.SendEnvelopeAsync(
            _author,
            conversation.Id,
            TestEnvelopes.For(_author),
            "whisper-read",
            CancellationToken.None);

        var conversations = await whispers.GetConversationsAsync(_peer, CancellationToken.None);
        var loaded = Assert.Single(conversations);
        Assert.Equal(1, loaded.UnreadCount);
        Assert.NotNull(loaded.LastReadAt);
    }

    private AttachmentService CreateAttachmentService() => new(
        _factory,
        new InfernoOptions { DataDirectory = _dataDirectory },
        TimeProvider.System,
        NullLogger<AttachmentService>.Instance);

    private Task<AttachmentDto> UploadAsync(
        AttachmentService service,
        string name,
        string content) => service.UploadAsync(
        _author,
        new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)),
        name,
        "text/plain",
        CancellationToken.None);

    private static User CreateUser(Guid id, string username) => new()
    {
        Id = id,
        Username = username,
        DisplayName = username,
        PasswordHash = "not-used",
        Role = InfernoRoles.Member,
        Accent = "#F2A65A",
        Status = string.Empty,
        CreatedAt = DateTimeOffset.UtcNow,
        LastSeenAt = DateTimeOffset.UtcNow
    };

    public void Dispose()
    {
        _factory.Dispose();
        try
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
        catch
        {
        }
    }
}

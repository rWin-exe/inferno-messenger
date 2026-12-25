using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Validation;
using Xunit;

namespace Inferno.Tests;

public sealed class WhisperAndContactTests : IDisposable
{
    private readonly SqliteTestFactory _factory = new();
    private readonly PresenceService _presence = new();
    private readonly Guid _a;
    private readonly Guid _b;
    private readonly Guid _c;

    public WhisperAndContactTests()
    {
        _a = Guid.NewGuid();
        _b = Guid.NewGuid();
        _c = Guid.NewGuid();
        using var db = _factory.CreateDbContext();
        db.Users.AddRange(
            CreateUser(_a, "alpha"),
            CreateUser(_b, "bravo"),
            CreateUser(_c, "charlie"));
        db.SaveChanges();
    }

    [Fact]
    public async Task GetOrCreate_ReturnsSameConversation_ForBothParticipants()
    {
        var service = CreateWhisperService();

        var first = await service.GetOrCreateAsync(_a, _b, CancellationToken.None);
        var second = await service.GetOrCreateAsync(_b, _a, CancellationToken.None);

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.Conversation.Id, second.Conversation.Id);
        Assert.Equal(_b, first.Conversation.OtherUser.Id);
        Assert.Equal(_a, second.Conversation.OtherUser.Id);
    }

    [Fact]
    public async Task Send_IsIdempotent_WithClientNonce()
    {
        var service = CreateWhisperService();
        var conversation = (await service.GetOrCreateAsync(_a, _b, CancellationToken.None)).Conversation;

        var first = await service.SendEnvelopeAsync(_a, conversation.Id, TestEnvelopes.For(_a), "nonce-123", CancellationToken.None);
        var second = await service.SendEnvelopeAsync(_a, conversation.Id, TestEnvelopes.For(_a), "nonce-123", CancellationToken.None);

        Assert.Equal(first.Message.Id, second.Message.Id);
        Assert.Equal(first.Message.EncryptedContent, second.Message.EncryptedContent);

        var page = await service.GetMessagesAsync(_a, conversation.Id, null, 50, CancellationToken.None);
        Assert.Single(page.Messages);
    }

    [Fact]
    public async Task A_Blank_Client_Nonce_Does_Not_Swallow_Later_Whispers()
    {
        var service = CreateWhisperService();
        var conversation = (await service.GetOrCreateAsync(_a, _b, CancellationToken.None)).Conversation;

        var first = await service.SendEnvelopeAsync(_a, conversation.Id, TestEnvelopes.For(_a), string.Empty, CancellationToken.None);
        var second = await service.SendEnvelopeAsync(_a, conversation.Id, TestEnvelopes.For(_a), string.Empty, CancellationToken.None);

        Assert.NotEqual(first.Message.Id, second.Message.Id);
        var page = await service.GetMessagesAsync(_a, conversation.Id, null, 50, CancellationToken.None);
        Assert.Equal(2, page.Messages.Count);
    }

    [Fact]
    public async Task EncryptedWhisper_IsStoredAsOpaqueCiphertext()
    {
        var service = CreateWhisperService();
        var conversation = (await service.GetOrCreateAsync(_a, _b, CancellationToken.None)).Conversation;
        var encrypted = TestEnvelopes.For(_a);

        var delivery = await service.SendEnvelopeAsync(_a, conversation.Id, encrypted, "encrypted-nonce", CancellationToken.None);

        Assert.Equal(encrypted, delivery.Message.EncryptedContent);

        var page = await service.GetMessagesAsync(_a, conversation.Id, null, 50, CancellationToken.None);
        Assert.Single(page.Messages);
        Assert.Equal(encrypted, page.Messages[0].EncryptedContent);

        // The list carries the newest message itself: the server has no preview.
        var conversations = await service.GetConversationsAsync(_b, CancellationToken.None);
        Assert.Equal(delivery.Message.Id, conversations[0].LastMessage?.Id);
        Assert.Equal(encrypted, conversations[0].LastMessage?.EncryptedContent);

        // Plaintext, an envelope in another format and one naming another
        // author are refused.
        Assert.Equal("encryption_required", (await Assert.ThrowsAsync<ChatException>(() =>
            service.SendWithAttachmentsAsync(_a, conversation.Id, "lesbar", "plain", null, null, null, CancellationToken.None))).Code);
        Assert.Equal("encrypted_content_invalid", (await Assert.ThrowsAsync<ChatException>(() =>
            service.SendEnvelopeAsync(_a, conversation.Id, "{\"v\":1}", "v1", CancellationToken.None))).Code);
        Assert.Equal("encrypted_content_invalid", (await Assert.ThrowsAsync<ChatException>(() =>
            service.SendEnvelopeAsync(_a, conversation.Id, TestEnvelopes.For(_b), "other", CancellationToken.None))).Code);
    }

    [Fact]
    public async Task History_RequiresParticipation()
    {
        var service = CreateWhisperService();
        var conversation = (await service.GetOrCreateAsync(_a, _b, CancellationToken.None)).Conversation;

        await Assert.ThrowsAsync<ChatException>(() =>
            service.GetMessagesAsync(_c, conversation.Id, null, 50, CancellationToken.None));
    }

    [Fact]
    public async Task MutedUser_CannotSendWhisper()
    {
        var service = CreateWhisperService();
        var conversation = (await service.GetOrCreateAsync(_a, _b, CancellationToken.None)).Conversation;

        await using (var db = _factory.CreateDbContext())
        {
            var user = await db.Users.FirstAsync(item => item.Id == _a);
            user.MutedUntil = DateTimeOffset.UtcNow.AddMinutes(10);
            await db.SaveChangesAsync();
        }

        var exception = await Assert.ThrowsAsync<ChatException>(() =>
            service.SendEnvelopeAsync(_a, conversation.Id, TestEnvelopes.For(_a), null, CancellationToken.None));
        Assert.Equal("muted", exception.Code);
    }

    [Fact]
    public async Task First_Whisper_From_A_New_Contact_Is_Unread_When_The_Recipient_Signs_In()
    {
        var service = CreateWhisperService();
        var conversation = (await service.GetOrCreateAsync(_a, _b, CancellationToken.None)).Conversation;
        await service.SendEnvelopeAsync(_a, conversation.Id, TestEnvelopes.For(_a), "first-contact-1", CancellationToken.None);
        await service.SendEnvelopeAsync(_a, conversation.Id, TestEnvelopes.For(_a), "first-contact-2", CancellationToken.None);

        // Bravo was offline the whole time and has never opened the conversation.
        var listed = Assert.Single(await service.GetConversationsAsync(_b, CancellationToken.None));
        Assert.Equal(2, listed.UnreadCount);

        // Loading the list is not reading: the count survives the next start.
        var again = Assert.Single(await service.GetConversationsAsync(_b, CancellationToken.None));
        Assert.Equal(2, again.UnreadCount);

        // The sender's own messages never count as unread for the sender.
        var own = Assert.Single(await service.GetConversationsAsync(_a, CancellationToken.None));
        Assert.Equal(0, own.UnreadCount);
    }

    [Fact]
    public async Task Whisper_Unread_Count_Is_Cleared_By_Marking_Read()
    {
        var service = CreateWhisperService();
        var conversation = (await service.GetOrCreateAsync(_a, _b, CancellationToken.None)).Conversation;
        await service.SendEnvelopeAsync(_a, conversation.Id, TestEnvelopes.For(_a), "mark-read-1", CancellationToken.None);
        Assert.Equal(1, Assert.Single(await service.GetConversationsAsync(_b, CancellationToken.None)).UnreadCount);

        await new ReadStateService(_factory, TimeProvider.System)
            .MarkReadAsync(_b, conversation.Id, true, readUpTo: null, CancellationToken.None);

        Assert.Equal(0, Assert.Single(await service.GetConversationsAsync(_b, CancellationToken.None)).UnreadCount);
    }

    [Fact]
    public async Task ContactService_AddsListsAndRemoves()
    {
        var service = new ContactService(_factory, _presence, TimeProvider.System);

        var added = await service.AddAsync(_a, _b, CancellationToken.None);
        Assert.Equal("Bravo", added.User.DisplayName);
        Assert.False(added.User.IsOnline);

        var list = await service.ListAsync(_a, CancellationToken.None);
        Assert.Single(list);

        Assert.True(await service.RemoveAsync(_a, _b, CancellationToken.None));
        Assert.Empty(await service.ListAsync(_a, CancellationToken.None));
    }

    [Fact]
    public async Task A_muted_member_cannot_open_new_conversations_but_keeps_the_existing_ones()
    {
        var service = CreateWhisperService();
        var existing = await service.GetOrCreateAsync(_a, _b, CancellationToken.None);
        await using (var db = _factory.CreateDbContext())
        {
            var muted = await db.Users.FindAsync(_a);
            muted!.MutedUntil = DateTimeOffset.UtcNow.AddMinutes(30);
            await db.SaveChangesAsync();
        }

        // A new conversation appears in the other member's list at once.
        var refused = await Assert.ThrowsAsync<ChatException>(() =>
            service.GetOrCreateAsync(_a, _c, CancellationToken.None));
        Assert.Equal("muted", refused.Code);

        var reopened = await service.GetOrCreateAsync(_a, _b, CancellationToken.None);
        Assert.False(reopened.Created);
        Assert.Equal(existing.Conversation.Id, reopened.Conversation.Id);
    }

    [Fact]
    public async Task Whisper_History_Pages_Through_Messages_Stored_In_The_Same_Tick()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero));
        var service = new WhisperService(_factory, _presence, clock, NullLogger<WhisperService>.Instance);
        var conversation = (await service.GetOrCreateAsync(_a, _b, CancellationToken.None)).Conversation;
        var sent = new List<Guid>();
        for (var index = 0; index < 5; index++)
        {
            sent.Add((await service.SendEnvelopeAsync(_a, conversation.Id, TestEnvelopes.For(_a), null, CancellationToken.None)).Message.Id);
        }

        var seen = new List<Guid>();
        var page = await service.GetMessagesAsync(_b, conversation.Id, null, null, 2, CancellationToken.None);
        seen.InsertRange(0, page.Messages.Select(message => message.Id));
        while (page.HasMore)
        {
            var oldest = page.Messages[0];
            page = await service.GetMessagesAsync(_b, conversation.Id, oldest.SentAt, oldest.Id, 2, CancellationToken.None);
            seen.InsertRange(0, page.Messages.Select(message => message.Id));
        }

        Assert.Equal(sent.Order(), seen.Order());
        Assert.Equal(seen.Count, seen.Distinct().Count());
    }

    private WhisperService CreateWhisperService() => new(
        _factory,
        _presence,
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
        CreatedAt = DateTimeOffset.UtcNow,
        LastSeenAt = DateTimeOffset.UtcNow
    };

    public void Dispose() => _factory.Dispose();
}

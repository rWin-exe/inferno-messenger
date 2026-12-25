using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Tests;

public sealed class ChatReliabilityTests : IDisposable
{
    private readonly SqliteTestFactory _factory = new();
    private readonly Guid _author = Guid.NewGuid();
    private readonly Guid _channel = Guid.NewGuid();

    public ChatReliabilityTests()
    {
        using var db = _factory.CreateDbContext();
        db.Users.Add(new User
        {
            Id = _author,
            Username = "author",
            DisplayName = "Author",
            PasswordHash = "not-used",
            Role = InfernoRoles.Member,
            Accent = "#F2A65A",
            Status = string.Empty,
            CreatedAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow
        });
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
    public async Task Send_IsIdempotent_WithClientNonce()
    {
        var service = new ChatService(
            _factory,
            TimeProvider.System,
            NullLogger<ChatService>.Instance);

        var first = await service.SendAsync(_author, _channel, "Hallo", "nonce-1", CancellationToken.None);
        var second = await service.SendAsync(_author, _channel, "Hallo", "nonce-1", CancellationToken.None);

        Assert.Equal(first.Message.Id, second.Message.Id);
        var page = await service.GetHistoryAsync(_author, _channel, null, 50, CancellationToken.None);
        Assert.Single(page.Messages);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_Blank_Client_Nonce_Does_Not_Swallow_Later_Messages(string blankNonce)
    {
        var service = new ChatService(
            _factory,
            TimeProvider.System,
            NullLogger<ChatService>.Instance);

        // A client that sends no usable nonce asks for no de-duplication.
        var first = await service.SendAsync(_author, _channel, "Erste", blankNonce, CancellationToken.None);
        var second = await service.SendAsync(_author, _channel, "Zweite", blankNonce, CancellationToken.None);

        Assert.NotEqual(first.Message.Id, second.Message.Id);
        Assert.Equal("Zweite", second.Message.Content);
        var page = await service.GetHistoryAsync(_author, _channel, null, 50, CancellationToken.None);
        Assert.Equal(2, page.Messages.Count);
    }

    [Fact]
    public async Task History_And_Search_Carry_The_Client_Nonce_Like_The_Live_Message()
    {
        var service = new ChatService(
            _factory,
            TimeProvider.System,
            NullLogger<ChatService>.Instance);
        var live = await service.SendAsync(_author, _channel, "Gebundene Nachricht", "nonce-history", CancellationToken.None);
        Assert.Equal("nonce-history", live.Message.ClientNonce);

        // Encrypted room messages sign this nonce in; a reader compares it with
        // what the server stored. Without it in the history every encrypted
        // room message loaded later was shown as replayed.
        var page = await service.GetHistoryAsync(_author, _channel, null, 50, CancellationToken.None);
        Assert.Equal("nonce-history", Assert.Single(page.Messages).ClientNonce);

        var found = await service.SearchAsync(_author, _channel, "Gebundene", 10, CancellationToken.None);
        Assert.Equal("nonce-history", Assert.Single(found).ClientNonce);
    }

    [Fact]
    public async Task Search_ReturnsOnlyPlaintextMatches()
    {
        var service = new ChatService(
            _factory,
            TimeProvider.System,
            NullLogger<ChatService>.Instance);
        await service.SendAsync(_author, _channel, "Der Drache schläft", "search-plain", CancellationToken.None);

        // Public rooms are never encrypted: an envelope there is refused.
        var refused = await Assert.ThrowsAsync<ChatException>(() => service.SendAsync(
            _author,
            _channel,
            string.Empty,
            "search-encrypted",
            null,
            TestEnvelopes.For(_author),
            CancellationToken.None));
        Assert.Equal("e2ee_public_room_unsupported", refused.Code);

        var results = await service.SearchAsync(
            _author,
            _channel,
            "Drache",
            30,
            CancellationToken.None);
        Assert.Single(results);
        Assert.Equal("Der Drache schläft", results[0].Content);
    }

    [Fact]
    public async Task EncryptedRoomMessage_IsStoredAsOpaqueCiphertext()
    {
        var service = new ChatService(
            _factory,
            TimeProvider.System,
            NullLogger<ChatService>.Instance);
        var privateRoom = Guid.NewGuid();
        await using (var db = _factory.CreateDbContext())
        {
            db.Channels.Add(new Channel
            {
                Id = privateRoom,
                Name = "bunker",
                Topic = string.Empty,
                Position = 1,
                IsPrivate = true,
                OwnerId = _author,
                CreatedAt = DateTimeOffset.UtcNow
            });
            db.ChannelMembers.Add(new ChannelMember { ChannelId = privateRoom, UserId = _author, JoinedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        var encrypted = TestEnvelopes.For(_author);
        var delivery = await service.SendAsync(
            _author,
            privateRoom,
            string.Empty,
            "encrypted-room",
            null,
            encrypted,
            CancellationToken.None);

        Assert.Equal(string.Empty, delivery.Message.Content);
        Assert.Equal(encrypted, delivery.Message.EncryptedContent);

        var page = await service.GetHistoryAsync(_author, privateRoom, null, 50, CancellationToken.None);
        Assert.Single(page.Messages);
        Assert.Equal(encrypted, page.Messages[0].EncryptedContent);

        await Assert.ThrowsAsync<ChatException>(() =>
            service.EditAsync(_author, delivery.Message.Id, "changed", CancellationToken.None));

        // Plaintext, an envelope in another format and one naming another
        // author are all refused there.
        Assert.Equal("encryption_required", (await Assert.ThrowsAsync<ChatException>(() =>
            service.SendAsync(_author, privateRoom, "lesbar", "plain", CancellationToken.None))).Code);
        Assert.Equal("encrypted_content_invalid", (await Assert.ThrowsAsync<ChatException>(() =>
            service.SendAsync(_author, privateRoom, string.Empty, "v1", null, "{\"v\":1}", CancellationToken.None))).Code);
        Assert.Equal("encrypted_content_invalid", (await Assert.ThrowsAsync<ChatException>(() =>
            service.SendAsync(_author, privateRoom, string.Empty, "other", null, TestEnvelopes.For(Guid.NewGuid()), CancellationToken.None))).Code);
    }

    [Fact]
    public async Task History_Pages_Through_Messages_Stored_In_The_Same_Tick()
    {
        // Every message gets the same send time: the cursor has to tell them
        // apart by id, or the ones next to a page boundary are skipped.
        var clock = new TestClock(new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero));
        var service = new ChatService(_factory, clock, NullLogger<ChatService>.Instance);
        var sent = new List<Guid>();
        for (var index = 0; index < 5; index++)
        {
            sent.Add((await service.SendAsync(_author, _channel, $"Nachricht {index}", null, CancellationToken.None)).Message.Id);
        }

        var seen = new List<Guid>();
        var page = await service.GetHistoryAsync(_author, _channel, null, null, 2, CancellationToken.None);
        seen.InsertRange(0, page.Messages.Select(message => message.Id));
        while (page.HasMore)
        {
            var oldest = page.Messages[0];
            page = await service.GetHistoryAsync(_author, _channel, oldest.SentAt, oldest.Id, 2, CancellationToken.None);
            seen.InsertRange(0, page.Messages.Select(message => message.Id));
        }

        Assert.Equal(sent.Order(), seen.Order());
        Assert.Equal(seen.Count, seen.Distinct().Count());

        // Without an id the send time alone still works as before.
        var byTime = await service.GetHistoryAsync(_author, _channel, clock.Now, 50, CancellationToken.None);
        Assert.Empty(byTime.Messages);
    }

    [Fact]
    public async Task Newer_Pages_Read_On_From_A_Cursor_Through_Messages_Of_The_Same_Tick()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero));
        var service = new ChatService(_factory, clock, NullLogger<ChatService>.Instance);
        var sent = new List<Guid>();
        for (var index = 0; index < 5; index++)
        {
            sent.Add((await service.SendAsync(_author, _channel, $"Gleichzeitig {index}", null, CancellationToken.None)).Message.Id);
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        sent.Add((await service.SendAsync(_author, _channel, "Später", null, CancellationToken.None)).Message.Id);
        var ordered = (await service.GetHistoryAsync(_author, _channel, null, 50, CancellationToken.None)).Messages;
        Assert.Equal(6, ordered.Count);

        // Start at the oldest, as after jumping to it, and read on.
        var cursor = ordered[0];
        var seen = new List<Guid>();
        MessagePageDto page;
        do
        {
            page = await service.GetNewerAsync(_author, _channel, cursor.SentAt, cursor.Id, 2, CancellationToken.None);
            seen.AddRange(page.Messages.Select(message => message.Id));
            cursor = page.Messages.Count > 0 ? page.Messages[^1] : cursor;
        }
        while (page.HasMore);

        Assert.Equal(ordered.Skip(1).Select(message => message.Id), seen);
        Assert.Empty((await service.GetNewerAsync(_author, _channel, cursor.SentAt, cursor.Id, 2, CancellationToken.None)).Messages);
    }

    [Fact]
    public async Task MutedUser_CannotSendRoomMessage()
    {
        using (var db = _factory.CreateDbContext())
        {
            var user = await db.Users.FirstAsync(item => item.Id == _author);
            user.MutedUntil = DateTimeOffset.UtcNow.AddMinutes(10);
            await db.SaveChangesAsync();
        }

        var service = new ChatService(
            _factory,
            TimeProvider.System,
            NullLogger<ChatService>.Instance);

        var exception = await Assert.ThrowsAsync<ChatException>(() =>
            service.SendAsync(_author, _channel, "Hallo", null, CancellationToken.None));
        Assert.Equal("muted", exception.Code);
    }

    public void Dispose() => _factory.Dispose();
}

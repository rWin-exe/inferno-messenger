using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// Shares of sender keys (and vault entries) are kept for as long as a stored
/// message or reaction names their key, or a device may still write under it,
/// and no longer.
/// </summary>
public sealed class SenderKeyServiceTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private readonly SqliteTestFactory _factory = new();
    private readonly Guid _alice = Guid.NewGuid();
    private readonly Guid _bob = Guid.NewGuid();
    private readonly Guid _room = Guid.NewGuid();
    private readonly Guid _whisper = Guid.NewGuid();

    public SenderKeyServiceTests()
    {
        using var db = _factory.CreateDbContext();
        db.Users.AddRange(CreateUser(_alice, "alice"), CreateUser(_bob, "bob"));
        db.Channels.Add(new Channel { Id = _room, Name = "bunker", IsPrivate = true, OwnerId = _alice, CreatedAt = Now });
        db.DirectConversations.Add(new DirectConversation
        {
            Id = _whisper,
            UserLowId = _alice < _bob ? _alice : _bob,
            UserHighId = _alice < _bob ? _bob : _alice,
            CreatedAt = Now
        });
        db.SaveChanges();
    }

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Shares_Go_Once_Nothing_Names_Their_Key_And_No_Device_Writes_Under_It()
    {
        var old = Now - SenderKeyService.MaxKeyUse - TimeSpan.FromHours(1);
        var kept = new[]
        {
            // Named by a room message, a whisper and a reaction: however old.
            await AddShareAsync(_room, Now.AddYears(-3)),
            await AddShareAsync(_whisper, Now.AddYears(-3)),
            await AddShareAsync(_room, Now.AddYears(-3)),

            // Nothing names them (yet), but a device may still write under them.
            await AddShareAsync(_whisper, Now - SenderKeyService.MaxKeyUse + TimeSpan.FromHours(1)),
            await AddShareAsync(_whisper, Now - SenderKeyService.MaxEphemeralKeyUse + TimeSpan.FromMinutes(5), ephemeral: true)
        };
        await NameAsync(roomMessageKey: kept[0], whisperKey: kept[1], reactionKey: kept[2]);
        await AddShareAsync(_room, old);
        await AddShareAsync(_whisper, Now - SenderKeyService.MaxEphemeralKeyUse - TimeSpan.FromMinutes(5), ephemeral: true);
        await AddShareAsync(Guid.NewGuid(), Now);

        var removed = await Service().CleanupAsync(Now, CancellationToken.None);

        Assert.Equal(3, removed);
        await using var db = _factory.CreateDbContext();
        Assert.Equal(kept.Order(), (await db.SenderKeyShares.Select(share => share.KeyId).ToListAsync()).Order());
    }

    [Fact]
    public async Task The_Cleanup_Walks_Every_Key_In_Steps()
    {
        var total = SenderKeyService.CleanupPageSize * 2 + 3;
        var named = new List<Guid>();
        await using (var db = _factory.CreateDbContext())
        {
            for (var index = 0; index < total; index++)
            {
                var keyId = Guid.NewGuid();
                db.SenderKeyShares.Add(Share(keyId, _room, Now.AddDays(-30), _bob));
                if (index % 7 == 0)
                {
                    named.Add(keyId);
                    db.Messages.Add(MessageUnder(keyId));
                }
            }

            await db.SaveChangesAsync();
        }

        var removed = await Service().CleanupAsync(Now, CancellationToken.None);

        Assert.Equal(total - named.Count, removed);
        await using var verify = _factory.CreateDbContext();
        Assert.Equal(named.Order(), (await verify.SenderKeyShares.Select(share => share.KeyId).ToListAsync()).Order());
    }

    [Fact]
    public async Task Vault_Entries_Follow_The_Same_Rule()
    {
        var named = Guid.NewGuid();
        var fresh = Guid.NewGuid();
        await using (var db = _factory.CreateDbContext())
        {
            db.VaultEntries.AddRange(
                Entry(named, _room, Now.AddYears(-1)),
                Entry(fresh, _whisper, Now.AddDays(-1)),
                Entry(Guid.NewGuid(), _whisper, Now - SenderKeyService.MaxKeyUse - TimeSpan.FromHours(1)),
                Entry(Guid.NewGuid(), Guid.NewGuid(), Now));
            db.Messages.Add(MessageUnder(named));
            await db.SaveChangesAsync();
        }

        var removed = await new VaultService(_factory, new TestClock(Now), NullLogger<VaultService>.Instance)
            .CleanupAsync(Now, CancellationToken.None);

        Assert.Equal(2, removed);
        await using var verify = _factory.CreateDbContext();
        Assert.Equal(
            new[] { named, fresh }.Order(),
            (await verify.VaultEntries.Select(entry => entry.KeyId).ToListAsync()).Order());
    }

    [Fact]
    public async Task Shares_For_An_Account_That_Is_Gone_Are_Removed()
    {
        var kept = await AddShareAsync(_room, Now);
        await AddShareAsync(_room, Now, recipient: Guid.NewGuid());

        await Service().CleanupAsync(Now, CancellationToken.None);

        await using var db = _factory.CreateDbContext();
        Assert.Equal(kept, Assert.Single(await db.SenderKeyShares.ToListAsync()).KeyId);
    }

    private SenderKeyService Service() => new(
        _factory,
        new TestClock(Now),
        NullLogger<SenderKeyService>.Instance);

    /// <summary>A room message, a whisper and a reaction written under the given keys.</summary>
    private async Task NameAsync(Guid roomMessageKey, Guid whisperKey, Guid reactionKey)
    {
        await using var db = _factory.CreateDbContext();
        var message = MessageUnder(roomMessageKey);
        db.Messages.Add(message);
        db.DirectMessages.Add(new DirectMessage
        {
            Id = Guid.NewGuid(),
            ConversationId = _whisper,
            AuthorId = _alice,
            EncryptedContent = "envelope",
            SenderKeyId = whisperKey,
            SentAt = Now
        });
        db.MessageReactions.Add(new MessageReaction
        {
            MessageId = message.Id,
            IsWhisper = false,
            UserId = _bob,
            EncryptedContent = "envelope",
            SenderKeyId = reactionKey,
            CreatedAt = Now
        });
        await db.SaveChangesAsync();
    }

    private Message MessageUnder(Guid keyId) => new()
    {
        Id = Guid.NewGuid(),
        ChannelId = _room,
        AuthorId = _alice,
        Content = string.Empty,
        EncryptedContent = "envelope",
        SenderKeyId = keyId,
        SentAt = Now
    };

    private VaultEntry Entry(Guid keyId, Guid conversationId, DateTimeOffset createdAt) => new()
    {
        UserId = _bob,
        ConversationId = conversationId,
        SenderDeviceId = Guid.NewGuid(),
        KeyId = keyId,
        Version = 1,
        Box = "box",
        CreatedAt = createdAt
    };

    private async Task<Guid> AddShareAsync(
        Guid conversationId,
        DateTimeOffset createdAt,
        Guid? recipient = null,
        bool ephemeral = false)
    {
        var keyId = Guid.NewGuid();
        await using var db = _factory.CreateDbContext();
        db.SenderKeyShares.Add(Share(keyId, conversationId, createdAt, recipient ?? _bob, ephemeral));
        await db.SaveChangesAsync();
        return keyId;
    }

    private SenderKeyShare Share(Guid keyId, Guid conversationId, DateTimeOffset createdAt, Guid recipient, bool ephemeral = false) => new()
    {
        KeyId = keyId,
        ConversationId = conversationId,
        SenderUserId = _alice,
        SenderDeviceId = Guid.NewGuid(),
        RecipientUserId = recipient,
        RecipientDeviceId = Guid.NewGuid(),
        Share = "share",
        Ephemeral = ephemeral,
        CreatedAt = createdAt
    };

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

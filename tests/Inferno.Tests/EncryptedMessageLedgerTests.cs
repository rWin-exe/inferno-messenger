using Inferno.Client.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class EncryptedMessageLedgerTests
{
    private static readonly Guid Account = Guid.NewGuid();
    private static readonly Guid Author = Guid.NewGuid();

    [Fact]
    public void The_same_envelope_under_another_message_id_is_a_replay()
    {
        var ledger = new EncryptedMessageLedger();
        var original = Guid.NewGuid();

        Assert.False(ledger.IsReplay(Account, "room:a", Author, "nonce-1", original));
        // Loaded again (another page, a reload): the same message.
        Assert.False(ledger.IsReplay(Account, "room:a", Author, "nonce-1", original));
        // The server hands it out again as a new message.
        Assert.True(ledger.IsReplay(Account, "room:a", Author, "nonce-1", Guid.NewGuid()));

        // Different conversation, author, account or nonce: different envelopes.
        Assert.False(ledger.IsReplay(Account, "room:b", Author, "nonce-1", Guid.NewGuid()));
        Assert.False(ledger.IsReplay(Account, "room:a", Guid.NewGuid(), "nonce-1", Guid.NewGuid()));
        Assert.False(ledger.IsReplay(Guid.NewGuid(), "room:a", Author, "nonce-1", Guid.NewGuid()));
        Assert.False(ledger.IsReplay(Account, "room:a", Author, "nonce-2", Guid.NewGuid()));
    }

    [Fact]
    public void The_record_survives_a_restart_and_expires()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-30T10:00:00Z"));
        var store = new MemoryLedgerStore();
        var first = new EncryptedMessageLedger(store, clock);
        var original = Guid.NewGuid();
        Assert.False(first.IsReplay(Account, "whisper:x", Author, "n", original));
        first.SaveNow();

        // A deleted message, handed out again after the app restarted.
        var restarted = new EncryptedMessageLedger(store, clock);
        Assert.True(restarted.IsReplay(Account, "whisper:x", Author, "n", Guid.NewGuid()));

        clock.Advance(EncryptedMessageLedger.Retention + TimeSpan.FromMinutes(1));
        var later = new EncryptedMessageLedger(store, clock);
        Assert.Equal(0, later.Count);
        Assert.False(later.IsReplay(Account, "whisper:x", Author, "n", Guid.NewGuid()));
    }

    [Fact]
    public void Only_a_hash_is_stored()
    {
        var store = new MemoryLedgerStore();
        var ledger = new EncryptedMessageLedger(store);
        ledger.IsReplay(Account, "room:secret-room", Author, "the-nonce", Guid.NewGuid());
        ledger.SaveNow();

        var entry = Assert.Single(store.Entries);
        Assert.Equal(32, entry.Key.Length);
        Assert.DoesNotContain("the-nonce", entry.Key, StringComparison.Ordinal);
    }

    [Fact]
    public void The_record_stays_bounded()
    {
        var ledger = new EncryptedMessageLedger();
        for (var index = 0; index <= EncryptedMessageLedger.Capacity; index++)
        {
            ledger.IsReplay(Account, "room:a", Author, $"n{index}", Guid.NewGuid());
        }

        Assert.True(ledger.Count <= EncryptedMessageLedger.Capacity);
    }

    [Fact]
    public void A_send_time_the_server_moved_is_shown_as_signed()
    {
        var server = DateTimeOffset.Parse("2026-11-30T10:00:00Z");
        E2eeWhisperPayload Signed(TimeSpan offset) =>
            new("text", SentAtUnixMs: server.Add(offset).ToUnixTimeMilliseconds(), Nonce: "n");

        // Clocks a few minutes apart are normal.
        Assert.Empty(E2eeService.SignedTimeNote(Signed(TimeSpan.FromMinutes(-9)), server));
        Assert.Empty(E2eeService.SignedTimeNote(new E2eeWhisperPayload("legacy"), server));
        Assert.Empty(E2eeService.SignedTimeNote(null, server));

        var moved = E2eeService.SignedTimeNote(Signed(TimeSpan.FromHours(-30)), server);
        Assert.NotEmpty(moved);
        Assert.Contains(
            server.AddHours(-30).ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture),
            moved,
            StringComparison.Ordinal);

        // Both findings, one line each.
        var file = new E2eeFileInfo(Guid.NewGuid(), "a.bin", "k", "h", 1);
        var both = E2eeService.IntegrityNote(
            Signed(TimeSpan.FromHours(5)) with { Files = [file] },
            [],
            server);
        Assert.Equal(2, both.Split('\n').Length);
        Assert.Empty(E2eeService.IntegrityNote(Signed(TimeSpan.Zero), [], server));
    }

    private sealed class MemoryLedgerStore : IMessageLedgerStore
    {
        public IReadOnlyList<MessageLedgerEntry> Entries { get; private set; } = [];

        public IReadOnlyList<MessageLedgerEntry> Load() => Entries;

        public void Save(IReadOnlyList<MessageLedgerEntry> entries) => Entries = [.. entries];
    }
}

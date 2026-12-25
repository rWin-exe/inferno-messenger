using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class AccountVaultCryptoTests
{
    private static readonly Guid Anna = Guid.NewGuid();

    private static VaultEntryRef Entry(string kind = "whisper") =>
        new(Anna, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), kind);

    [Fact]
    public void A_vault_entry_opens_only_for_its_sender_key_and_vault_key()
    {
        var key = AccountVaultCrypto.NewVaultKey(1);
        var entry = Entry();
        var chainKey = E2eeV2Crypto.NewChainKey();
        var box = AccountVaultCrypto.SealEntry(key, entry, chainKey);

        Assert.Equal(AccountVaultCrypto.EntryLength, box.Length);
        Assert.Equal(chainKey, AccountVaultCrypto.TryOpenEntry(key, entry, box));

        // Moved to another account, conversation, sender, key or kind, or opened with another vault key.
        Assert.Null(AccountVaultCrypto.TryOpenEntry(key, entry with { UserId = Guid.NewGuid() }, box));
        Assert.Null(AccountVaultCrypto.TryOpenEntry(key, entry with { ConversationId = Guid.NewGuid() }, box));
        Assert.Null(AccountVaultCrypto.TryOpenEntry(key, entry with { SenderUserId = Guid.NewGuid() }, box));
        Assert.Null(AccountVaultCrypto.TryOpenEntry(key, entry with { SenderDeviceId = Guid.NewGuid() }, box));
        Assert.Null(AccountVaultCrypto.TryOpenEntry(key, entry with { KeyId = Guid.NewGuid() }, box));
        Assert.Null(AccountVaultCrypto.TryOpenEntry(key, entry with { Kind = "room" }, box));
        Assert.Null(AccountVaultCrypto.TryOpenEntry(AccountVaultCrypto.NewVaultKey(1), entry, box));
        Assert.Null(AccountVaultCrypto.TryOpenEntry(key with { Version = 2 }, entry, box));
        Assert.Null(AccountVaultCrypto.TryOpenEntry(key, entry, box[..^4] + "AAAA"));
        Assert.Null(AccountVaultCrypto.TryOpenEntry(key, entry, null));
    }

    [Fact]
    public void A_vault_record_opens_only_as_the_revision_kind_and_account_it_was_sealed_for()
    {
        var key = AccountVaultCrypto.NewVaultKey(3);
        var document = "{\"v\":1,\"contacts\":{}}"u8.ToArray();
        var box = AccountVaultCrypto.SealRecord(key, Anna, "trust", 7, document);

        Assert.True(AccountVaultCrypto.IsRecordBox(box));
        Assert.Equal(document, AccountVaultCrypto.TryOpenRecord(key, Anna, "trust", 7, box));
        // A fresh nonce each time: the same document twice is not the same box.
        Assert.NotEqual(box, AccountVaultCrypto.SealRecord(key, Anna, "trust", 7, document));

        // Moved to another account or kind, handed out as another revision,
        // or opened with another vault key (or another version of it).
        Assert.Null(AccountVaultCrypto.TryOpenRecord(key, Guid.NewGuid(), "trust", 7, box));
        Assert.Null(AccountVaultCrypto.TryOpenRecord(key, Anna, "other", 7, box));
        Assert.Null(AccountVaultCrypto.TryOpenRecord(key, Anna, "trust", 6, box));
        Assert.Null(AccountVaultCrypto.TryOpenRecord(key, Anna, "trust", 8, box));
        Assert.Null(AccountVaultCrypto.TryOpenRecord(key with { Version = 2 }, Anna, "trust", 7, box));
        Assert.Null(AccountVaultCrypto.TryOpenRecord(AccountVaultCrypto.NewVaultKey(3), Anna, "trust", 7, box));

        // Changed on the way: any byte of nonce, document or tag.
        var bytes = Convert.FromBase64String(box);
        foreach (var index in new[] { 0, 12, bytes.Length - 1 })
        {
            var tampered = (byte[])bytes.Clone();
            tampered[index] ^= 0x01;
            Assert.Null(AccountVaultCrypto.TryOpenRecord(key, Anna, "trust", 7, Convert.ToBase64String(tampered)));
        }

        Assert.Null(AccountVaultCrypto.TryOpenRecord(key, Anna, "trust", 7, box[..^4]));
        Assert.Null(AccountVaultCrypto.TryOpenRecord(key, Anna, "trust", 7, "not base64!"));
        Assert.Null(AccountVaultCrypto.TryOpenRecord(key, Anna, "trust", 7, null));
        Assert.Null(AccountVaultCrypto.TryOpenRecord(key, Anna, "trust", 0, box));
    }

    [Fact]
    public void A_vault_record_has_a_size_limit_and_a_plain_kind()
    {
        var key = AccountVaultCrypto.NewVaultKey(1);
        var largest = new byte[AccountVaultCrypto.MaxRecordPlaintextLength];
        var box = AccountVaultCrypto.SealRecord(key, Anna, "trust", 1, largest);

        Assert.True(box.Length <= AccountVaultCrypto.MaxRecordLength);
        Assert.True(AccountVaultCrypto.IsRecordBox(box));
        Assert.Equal(largest, AccountVaultCrypto.TryOpenRecord(key, Anna, "trust", 1, box));
        Assert.Throws<ArgumentException>(() =>
            AccountVaultCrypto.SealRecord(key, Anna, "trust", 1, new byte[AccountVaultCrypto.MaxRecordPlaintextLength + 1]));

        // Longer than any record: refused before anything is decoded.
        var tooLong = new string('A', AccountVaultCrypto.MaxRecordLength + 4);
        Assert.False(AccountVaultCrypto.IsRecordBox(tooLong));
        Assert.Null(AccountVaultCrypto.TryOpenRecord(key, Anna, "trust", 1, tooLong));
        Assert.False(AccountVaultCrypto.IsRecordBox("AAAA"));
        Assert.False(AccountVaultCrypto.IsRecordBox(null));

        // A kind cannot carry the separator of what is bound to the record.
        Assert.Throws<ArgumentException>(() => AccountVaultCrypto.SealRecord(key, Anna, "trust|7", 1, []));
        Assert.Throws<ArgumentException>(() => AccountVaultCrypto.SealRecord(key, Anna, "Trust", 1, []));
        Assert.Throws<ArgumentException>(() => AccountVaultCrypto.SealRecord(key, Anna, string.Empty, 1, []));
        Assert.Throws<ArgumentException>(() => AccountVaultCrypto.SealRecord(key, Anna, "trust", 0, []));
        Assert.True(AccountVaultCrypto.IsRecordKind("trust"));
        Assert.False(AccountVaultCrypto.IsRecordKind(new string('a', AccountVaultCrypto.MaxRecordKindLength + 1)));
    }

    [Fact]
    public void A_vault_key_is_taken_only_with_the_identitys_signature_and_only_by_its_device()
    {
        var identity = AccountIdentityCrypto.Generate();
        var ecdh = E2eeCrypto.GenerateKeyPair();
        var kem = HybridKem.GenerateKemKeyPair();
        var device = Guid.NewGuid();
        var keys = new HybridKeys(ecdh.PrivateKey, kem.PrivateKey);
        var key = AccountVaultCrypto.NewVaultKey(3);
        var (box, signature) = AccountVaultCrypto.SealVaultKey(key, Anna, device, new HybridRecipient(ecdh.PublicKey, kem.PublicKey), identity.PrivateKey);

        var opened = AccountVaultCrypto.TryOpenVaultKey(3, box, signature, Anna, device, keys, identity.PublicKey);
        Assert.NotNull(opened);
        Assert.Equal(key.Key, opened.Key);
        Assert.True(AccountVaultCrypto.IsSignedVaultKey(identity.PublicKey, Anna, device, 3, box, signature));

        // Another identity, version, device or account.
        Assert.Null(AccountVaultCrypto.TryOpenVaultKey(3, box, signature, Anna, device, keys, AccountIdentityCrypto.Generate().PublicKey));
        Assert.Null(AccountVaultCrypto.TryOpenVaultKey(4, box, signature, Anna, device, keys, identity.PublicKey));
        Assert.Null(AccountVaultCrypto.TryOpenVaultKey(3, box, signature, Anna, Guid.NewGuid(), keys, identity.PublicKey));
        Assert.Null(AccountVaultCrypto.TryOpenVaultKey(3, box, signature, Guid.NewGuid(), device, keys, identity.PublicKey));

        // A key the server seals for the device itself carries no signature of the identity.
        var forged = Convert.ToBase64String(HybridKem.Seal(
            AccountVaultCrypto.NewVaultKey(3).Key, new HybridRecipient(ecdh.PublicKey, kem.PublicKey), "vault-key", "x"u8));
        Assert.Null(AccountVaultCrypto.TryOpenVaultKey(3, forged, signature, Anna, device, keys, identity.PublicKey));
    }

    [Fact]
    public void The_recovery_key_opens_the_whole_bundle_and_nothing_else_does()
    {
        var identity = AccountIdentityCrypto.Generate();
        var bundle = new AccountKeyBundle(
            identity.PrivateKey,
            [AccountVaultCrypto.NewVaultKey(1), AccountVaultCrypto.NewVaultKey(2)],
            AccountVaultCrypto.NewRecoveryKey());
        var envelope = AccountVaultCrypto.SealRecovery(bundle, Anna);

        var opened = AccountVaultCrypto.TryOpenRecovery(envelope, bundle.RecoveryKey, Anna);
        Assert.NotNull(opened);
        Assert.Equal(identity.PrivateKey, opened.IdentityPrivateKey);
        Assert.Equal(bundle.RecoveryKey, opened.RecoveryKey);
        Assert.Equal(2, opened.CurrentVaultKey.Version);
        Assert.Equal(bundle.VaultKeys.Select(key => key.Key), opened.VaultKeys.Select(key => key.Key));

        // Typed as people type it.
        var typed = bundle.RecoveryKey.Replace("-", " ", StringComparison.Ordinal).ToLowerInvariant();
        Assert.NotNull(AccountVaultCrypto.TryOpenRecovery(envelope, typed, Anna));

        Assert.Null(AccountVaultCrypto.TryOpenRecovery(envelope, AccountVaultCrypto.NewRecoveryKey(), Anna));
        Assert.Null(AccountVaultCrypto.TryOpenRecovery(envelope, bundle.RecoveryKey, Guid.NewGuid()));
        Assert.Null(AccountVaultCrypto.TryOpenRecovery(envelope[..^8] + "AAAAAAAA", bundle.RecoveryKey, Anna));
        Assert.Null(AccountVaultCrypto.TryOpenRecovery(envelope, "not a key", Anna));
    }

    [Theory]
    [InlineData("abcd-efgh-ijkl-mnop-qrst-uvwx-yz23-4567", "ABCD-EFGH-IJKL-MNOP-QRST-UVWX-YZ23-4567")]
    [InlineData("ABCD EFGH IJKL MNOP QRST UVWX YZ23 4567", "ABCD-EFGH-IJKL-MNOP-QRST-UVWX-YZ23-4567")]
    [InlineData("AbCdEfGhIjKlMn0pQrStUvWxYz234567", "ABCD-EFGH-IJKL-MNOP-QRST-UVWX-YZ23-4567")]
    [InlineData("ABCD-EFGH-1JKL-MNOP-QRST-UVWX-YZ23-4567", "ABCD-EFGH-IJKL-MNOP-QRST-UVWX-YZ23-4567")]
    public void A_recovery_key_is_read_as_typed(string typed, string expected) =>
        Assert.Equal(expected, AccountVaultCrypto.NormalizeRecoveryKey(typed));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ABCD-EFGH")]
    [InlineData("ABCD-EFGH-IJKL-MNOP-QRST-UVWX-YZ23-456")]
    [InlineData("ABCD-EFGH-IJKL-MNOP-QRST-UVWX-YZ23-45679")]
    public void Anything_else_is_no_recovery_key(string? typed) =>
        Assert.Null(AccountVaultCrypto.NormalizeRecoveryKey(typed));

    [Fact]
    public void A_new_recovery_key_is_eight_groups_of_four()
    {
        var key = AccountVaultCrypto.NewRecoveryKey();

        Assert.Matches("^[A-Z2-7]{4}(-[A-Z2-7]{4}){7}$", key);
        Assert.NotEqual(key, AccountVaultCrypto.NewRecoveryKey());
    }

    [Fact]
    public void A_bundle_with_an_unusable_part_is_refused()
    {
        var identity = AccountIdentityCrypto.Generate();
        var good = new AccountKeyBundle(identity.PrivateKey, [AccountVaultCrypto.NewVaultKey(1)], AccountVaultCrypto.NewRecoveryKey());

        Assert.False(AccountVaultCrypto.DeserializeBundle(AccountVaultCrypto.SerializeBundle(good))!.RecoveryKeyKept);
        Assert.True(AccountVaultCrypto.DeserializeBundle(AccountVaultCrypto.SerializeBundle(good with { RecoveryKeyKept = true }))!.RecoveryKeyKept);
        Assert.Null(AccountVaultCrypto.DeserializeBundle(AccountVaultCrypto.SerializeBundle(good with { IdentityPrivateKey = "AAAA" })));
        Assert.Null(AccountVaultCrypto.DeserializeBundle(AccountVaultCrypto.SerializeBundle(good with { RecoveryKey = "nope" })));
        Assert.Null(AccountVaultCrypto.DeserializeBundle(AccountVaultCrypto.SerializeBundle(good with { VaultKeys = [] })));
        Assert.Null(AccountVaultCrypto.DeserializeBundle(AccountVaultCrypto.SerializeBundle(good with { VaultKeys = [new VaultKey(1, new byte[5])] })));
        Assert.Null(AccountVaultCrypto.DeserializeBundle(AccountVaultCrypto.SerializeBundle(
            good with { VaultKeys = [AccountVaultCrypto.NewVaultKey(1), AccountVaultCrypto.NewVaultKey(1)] })));
        Assert.Null(AccountVaultCrypto.DeserializeBundle("{}"u8));
    }
}

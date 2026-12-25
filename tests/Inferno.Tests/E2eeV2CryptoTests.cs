using System.Text.Json;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class E2eeV2CryptoTests
{
    private static readonly Guid Conversation = Guid.NewGuid();
    private static readonly Guid Sender = Guid.NewGuid();
    private static readonly Guid SenderDevice = Guid.NewGuid();

    private sealed record Device(Guid Id, E2eeKeyPair Ecdh, E2eeKeyPair Kem)
    {
        public HybridRecipient Recipient => new(Ecdh.PublicKey, Kem.PublicKey);

        public HybridKeys Keys => new(Ecdh.PrivateKey, Kem.PrivateKey);
    }

    private static Device NewDevice() => new(Guid.NewGuid(), E2eeCrypto.GenerateKeyPair(), HybridKem.GenerateKemKeyPair());

    private static E2eeSenderKeyContext Context(Guid? keyId = null, string kind = "room") =>
        new(Conversation, Sender, SenderDevice, keyId ?? Guid.NewGuid(), kind);

    [Fact]
    public void A_kem_key_pair_has_the_sizes_of_ml_kem_768_and_its_public_key_follows_from_the_private_one()
    {
        var pair = HybridKem.GenerateKemKeyPair();
        Assert.Equal(HybridKem.KemPublicKeyLength, Convert.FromBase64String(pair.PublicKey).Length);
        Assert.Equal(64, Convert.FromBase64String(pair.PrivateKey).Length);
        Assert.True(HybridKem.IsValidKemPublicKey(pair.PublicKey));
        Assert.Equal(pair.PublicKey, HybridKem.KemPublicKeyOf(pair.PrivateKey));
        Assert.False(HybridKem.IsValidKemPublicKey(null));
        Assert.False(HybridKem.IsValidKemPublicKey(Convert.ToBase64String(new byte[100])));
        Assert.False(HybridKem.IsValidKemPublicKey("not base64"));
        Assert.Null(HybridKem.KemPublicKeyOf("AAAA"));
    }

    [Fact]
    public void A_share_opens_for_its_recipient_device_and_for_nobody_else()
    {
        var recipient = NewDevice();
        var other = NewDevice();
        var context = Context();
        var key = E2eeV2Crypto.NewChainKey();
        var share = E2eeV2Crypto.WrapSenderKey(key, context, recipient.Id, recipient.Recipient);

        Assert.Equal(E2eeV2Crypto.ShareLength, share.Length);
        Assert.Equal(key, E2eeV2Crypto.TryUnwrapSenderKey(share, context, recipient.Id, recipient.Keys));

        // Another device, or the right device under another id.
        Assert.Null(E2eeV2Crypto.TryUnwrapSenderKey(share, context, other.Id, other.Keys));
        Assert.Null(E2eeV2Crypto.TryUnwrapSenderKey(share, context, other.Id, recipient.Keys));

        // Moved to another conversation, sender, key or kind.
        Assert.Null(E2eeV2Crypto.TryUnwrapSenderKey(share, context with { ConversationId = Guid.NewGuid() }, recipient.Id, recipient.Keys));
        Assert.Null(E2eeV2Crypto.TryUnwrapSenderKey(share, context with { SenderDeviceId = Guid.NewGuid() }, recipient.Id, recipient.Keys));
        Assert.Null(E2eeV2Crypto.TryUnwrapSenderKey(share, context with { KeyId = Guid.NewGuid() }, recipient.Id, recipient.Keys));
        Assert.Null(E2eeV2Crypto.TryUnwrapSenderKey(share, context with { Kind = "whisper" }, recipient.Id, recipient.Keys));
        Assert.Null(E2eeV2Crypto.TryUnwrapSenderKey("{}", context, recipient.Id, recipient.Keys));
        Assert.Null(E2eeV2Crypto.TryUnwrapSenderKey(null, context, recipient.Id, recipient.Keys));
    }

    [Fact]
    public void A_share_needs_both_private_keys()
    {
        // Each of the two secrets alone opens nothing: with only the ECDH
        // key (a quantum computer's yield) or only the KEM key, the share
        // stays shut.
        var recipient = NewDevice();
        var context = Context();
        var share = E2eeV2Crypto.WrapSenderKey(E2eeV2Crypto.NewChainKey(), context, recipient.Id, recipient.Recipient);

        Assert.Null(E2eeV2Crypto.TryUnwrapSenderKey(share, context, recipient.Id, new HybridKeys(recipient.Ecdh.PrivateKey, HybridKem.GenerateKemKeyPair().PrivateKey)));
        Assert.Null(E2eeV2Crypto.TryUnwrapSenderKey(share, context, recipient.Id, new HybridKeys(E2eeCrypto.GenerateKeyPair().PrivateKey, recipient.Kem.PrivateKey)));
        Assert.Null(E2eeV2Crypto.TryUnwrapSenderKey(share, context, recipient.Id, new HybridKeys(recipient.Ecdh.PrivateKey, string.Empty)));
        Assert.Null(E2eeV2Crypto.TryUnwrapSenderKey(share, context, recipient.Id, new HybridKeys(string.Empty, recipient.Kem.PrivateKey)));
    }

    [Fact]
    public void A_share_of_the_wrong_length_is_not_opened()
    {
        var recipient = NewDevice();
        var context = Context();
        var share = E2eeV2Crypto.WrapSenderKey(E2eeV2Crypto.NewChainKey(), context, recipient.Id, recipient.Recipient);

        Assert.Null(E2eeV2Crypto.TryUnwrapSenderKey(share[..^4], context, recipient.Id, recipient.Keys));
        Assert.Null(E2eeV2Crypto.TryUnwrapSenderKey(share + "AAAA", context, recipient.Id, recipient.Keys));
        Assert.Null(E2eeV2Crypto.TryUnwrapSenderKey(new string('!', share.Length), context, recipient.Id, recipient.Keys));
    }

    [Fact]
    public void Messages_of_one_sender_key_each_have_their_own_key_and_open_in_any_order()
    {
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        var context = Context();
        var root = E2eeV2Crypto.NewChainKey();
        var envelopes = Enumerable.Range(0, 5)
            .Select(counter => E2eeV2Crypto.Encrypt($"message {counter}", context, signing.PrivateKey, E2eeV2Crypto.ChainKeyAt(root, counter), counter))
            .ToArray();

        foreach (var counter in new[] { 3, 0, 4, 1, 2 })
        {
            var header = E2eeV2Crypto.TryReadHeader(envelopes[counter])!;
            Assert.Equal(new E2eeV2Header(Sender, SenderDevice, context.KeyId, counter), header);
            Assert.True(E2eeCrypto.TryGetSenderDeviceId(envelopes[counter], out var device));
            Assert.Equal(SenderDevice, device);
            Assert.Equal(
                $"message {counter}",
                E2eeV2Crypto.TryDecrypt(envelopes[counter], Conversation, Sender, SenderDevice, signing.PublicKey, E2eeV2Crypto.ChainKeyAt(root, counter), "room"));
        }

        // The key of one message opens no other, and walking the chain in
        // steps arrives where one jump does.
        Assert.Null(E2eeV2Crypto.TryDecrypt(envelopes[1], Conversation, Sender, SenderDevice, signing.PublicKey, E2eeV2Crypto.ChainKeyAt(root, 2), "room"));
        Assert.Equal(E2eeV2Crypto.ChainKeyAt(root, 7), E2eeV2Crypto.ChainKeyAt(E2eeV2Crypto.ChainKeyAt(root, 3), 4));
        Assert.NotEqual(root, E2eeV2Crypto.ChainKeyAt(root, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => E2eeV2Crypto.ChainKeyAt(root, E2eeV2Crypto.MaxCounter + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => E2eeV2Crypto.Encrypt("x", context, signing.PrivateKey, root, E2eeV2Crypto.MaxCounter));
    }

    [Fact]
    public void A_message_is_bound_to_its_conversation_sender_and_signature()
    {
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        var context = Context();
        var root = E2eeV2Crypto.NewChainKey();
        var envelope = E2eeV2Crypto.Encrypt("hello", context, signing.PrivateKey, root, 0);

        Assert.Equal("hello", E2eeV2Crypto.TryDecrypt(envelope, Conversation, Sender, SenderDevice, signing.PublicKey, root, "room"));
        Assert.Null(E2eeV2Crypto.TryDecrypt(envelope, Guid.NewGuid(), Sender, SenderDevice, signing.PublicKey, root, "room"));
        Assert.Null(E2eeV2Crypto.TryDecrypt(envelope, Conversation, Guid.NewGuid(), SenderDevice, signing.PublicKey, root, "room"));
        Assert.Null(E2eeV2Crypto.TryDecrypt(envelope, Conversation, Sender, Guid.NewGuid(), signing.PublicKey, root, "room"));
        Assert.Null(E2eeV2Crypto.TryDecrypt(envelope, Conversation, Sender, SenderDevice, signing.PublicKey, root, "whisper"));
        Assert.Null(E2eeV2Crypto.TryDecrypt(envelope, Conversation, Sender, SenderDevice, E2eeCrypto.GenerateSigningKeyPair().PublicKey, root, "room"));

        // A member knows the sender key. It can read, but what it writes
        // with it does not carry the sender's signature.
        var forged = E2eeV2Crypto.Encrypt("forged", context, E2eeCrypto.GenerateSigningKeyPair().PrivateKey, root, 1);
        Assert.Null(E2eeV2Crypto.TryDecrypt(forged, Conversation, Sender, SenderDevice, signing.PublicKey, E2eeV2Crypto.ChainKeyAt(root, 1), "room"));

        // Neither does a message whose counter was changed on the way.
        var moved = envelope.Replace("\"counter\":0", "\"counter\":1", StringComparison.Ordinal);
        Assert.NotEqual(envelope, moved);
        Assert.Null(E2eeV2Crypto.TryDecrypt(moved, Conversation, Sender, SenderDevice, signing.PublicKey, E2eeV2Crypto.ChainKeyAt(root, 1), "room"));
    }
}

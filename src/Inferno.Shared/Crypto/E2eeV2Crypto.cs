using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Inferno.Shared.Crypto;

/// <summary>What a sender key belongs to: one sending device in one conversation.</summary>
/// <param name="Kind">
/// "whisper" or "room", as in version 1; with
/// <see cref="E2eeV2Crypto.EphemeralKind"/> for a key of a disappearing
/// conversation.
/// </param>
public sealed record E2eeSenderKeyContext(
    Guid ConversationId,
    Guid SenderUserId,
    Guid SenderDeviceId,
    Guid KeyId,
    string Kind);

/// <summary>The part of a version 2 envelope that says which key opens it (unauthenticated until it is opened).</summary>
public sealed record E2eeV2Header(Guid SenderUserId, Guid SenderDeviceId, Guid KeyId, int Counter);

public sealed record E2eeV2Envelope(
    int Version,
    Guid SenderUserId,
    Guid SenderDeviceId,
    Guid KeyId,
    int Counter,
    string Nonce,
    string Ciphertext,
    string Tag,
    string? Signature = null);

/// <summary>
/// End-to-end encryption, version 2: sender keys and a hybrid key wrap.
/// <para>
/// A sending device has one <b>sender key</b> per conversation and set of
/// recipient devices. It hands the key to each of those devices once (a
/// <i>share</i>, kept by the server) and then encrypts every message once,
/// however many devices read it. Each message has its own key, taken from a
/// hash chain that starts at the sender key, and carries the sending
/// device's signature as in version 1: knowing the sender key lets a member
/// read, not write in the sender's name.
/// </para>
/// <para>
/// A share is a <see cref="HybridKem"/> box: opening it takes both the
/// recipient device's ECDH and ML-KEM-768 keys.
/// </para>
/// <para>
/// What this does not give: forward secrecy against a stolen device. The
/// history stays on the server and readable by the devices it was written
/// for, so a share stays openable with the device's keys for as long as
/// the messages exist.
/// </para>
/// </summary>
public static class E2eeV2Crypto
{
    public const int Version = 2;
    public const int ChainKeyLength = 32;

    /// <summary>Messages one sender key encrypts at most; a recipient walks the chain no further.</summary>
    public const int MaxCounter = 4096;

    /// <summary>Length of a share: a <see cref="HybridKem"/> box around one sender key, as Base64.</summary>
    public static readonly int ShareLength = HybridKem.Base64Length(ChainKeyLength);

    private const string SharePurpose = "sender-key";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static byte[] NewChainKey() => RandomNumberGenerator.GetBytes(ChainKeyLength);

    /// <summary>
    /// The kind of a sender key of a disappearing conversation. It is part
    /// of what a share and every message under the key are bound to: a key
    /// the sender made ephemeral opens only as ephemeral, so nobody can have
    /// a recipient keep it in the vault.
    /// </summary>
    public static string EphemeralKind(string kind) => kind + "-ephemeral";

    public static bool IsEphemeralKind(string kind) => kind.EndsWith("-ephemeral", StringComparison.Ordinal);

    /// <summary>The chain key <paramref name="steps"/> messages after <paramref name="from"/>.</summary>
    public static byte[] ChainKeyAt(ReadOnlySpan<byte> from, int steps)
    {
        if (from.Length != ChainKeyLength || steps is < 0 or > MaxCounter)
        {
            throw new ArgumentOutOfRangeException(nameof(steps));
        }

        var current = from.ToArray();
        Span<byte> next = stackalloc byte[ChainKeyLength];
        for (var step = 0; step < steps; step++)
        {
            HMACSHA256.HashData(current, [0x02], next);
            next.CopyTo(current);
        }

        CryptographicOperations.ZeroMemory(next);
        return current;
    }

    /// <summary>Wraps a sender key for one recipient device.</summary>
    /// <exception cref="E2eeException">The device's keys are not usable.</exception>
    public static string WrapSenderKey(
        ReadOnlySpan<byte> chainKey,
        E2eeSenderKeyContext context,
        Guid recipientDeviceId,
        HybridRecipient recipient)
    {
        if (chainKey.Length != ChainKeyLength)
        {
            throw new ArgumentException("A sender key has 32 bytes.", nameof(chainKey));
        }

        return Convert.ToBase64String(HybridKem.Seal(chainKey, recipient, SharePurpose, ShareContext(context, recipientDeviceId)));
    }

    /// <summary>Opens a share with the recipient device's two private keys; null if it is not for them.</summary>
    public static byte[]? TryUnwrapSenderKey(
        string? share,
        E2eeSenderKeyContext context,
        Guid recipientDeviceId,
        HybridKeys keys)
    {
        if (share is null || share.Length != ShareLength)
        {
            return null;
        }

        try
        {
            return HybridKem.TryOpen(
                Convert.FromBase64String(share), keys, SharePurpose, ShareContext(context, recipientDeviceId), ChainKeyLength);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Encrypts one message. <paramref name="chainKey"/> is the chain key
    /// at <paramref name="counter"/>; the caller moves it on afterwards and
    /// never uses a counter twice.
    /// </summary>
    public static string Encrypt(
        string plaintext,
        E2eeSenderKeyContext context,
        string signingPrivateKey,
        ReadOnlySpan<byte> chainKey,
        int counter)
    {
        if (plaintext.Length > E2eeCrypto.MaxPayloadLength)
        {
            throw new E2eeException("The message is too long for an encrypted whisper.", E2eeErrorCodes.PayloadTooLong);
        }

        if (chainKey.Length != ChainKeyLength || counter is < 0 or >= MaxCounter)
        {
            throw new ArgumentOutOfRangeException(nameof(counter));
        }

        var messageKey = MessageKey(chainKey);
        var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var ciphertext = new byte[plaintextBytes.Length];
            var tag = new byte[16];
            using (var cipher = new AesGcm(messageKey, 16))
            {
                cipher.Encrypt(nonce, plaintextBytes, ciphertext, tag, MessageAad(context, counter));
            }

            var envelope = new E2eeV2Envelope(
                Version,
                context.SenderUserId,
                context.SenderDeviceId,
                context.KeyId,
                counter,
                Convert.ToBase64String(nonce),
                Convert.ToBase64String(ciphertext),
                Convert.ToBase64String(tag));
            using var signer = ECDsa.Create();
            signer.ImportPkcs8PrivateKey(Convert.FromBase64String(signingPrivateKey), out _);
            var signature = signer.SignData(
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope, JsonOptions)),
                HashAlgorithmName.SHA256);
            var json = JsonSerializer.Serialize(envelope with { Signature = Convert.ToBase64String(signature) }, JsonOptions);
            if (json.Length > E2eeCrypto.MaxEnvelopeLength)
            {
                throw new E2eeException("The encrypted envelope is too large.", E2eeErrorCodes.EnvelopeTooLarge);
            }

            return json;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(messageKey);
            CryptographicOperations.ZeroMemory(plaintextBytes);
        }
    }

    /// <summary>Which key a version 2 envelope names; null for anything else.</summary>
    public static E2eeV2Header? TryReadHeader(string? envelopeJson)
    {
        if (string.IsNullOrWhiteSpace(envelopeJson) || envelopeJson.Length > E2eeCrypto.MaxEnvelopeLength)
        {
            return null;
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<E2eeV2Envelope>(envelopeJson, JsonOptions);
            return envelope is { Version: Version, Counter: >= 0 and < MaxCounter } && envelope.KeyId != Guid.Empty
                ? new E2eeV2Header(envelope.SenderUserId, envelope.SenderDeviceId, envelope.KeyId, envelope.Counter)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Opens a message with the chain key at its counter. The envelope has
    /// to name the sender and conversation it was fetched for and carry the
    /// sending device's signature.
    /// </summary>
    public static string? TryDecrypt(
        string? envelopeJson,
        Guid conversationId,
        Guid senderUserId,
        Guid senderDeviceId,
        string? senderSigningPublicKey,
        ReadOnlySpan<byte> chainKey,
        string kind)
    {
        if (string.IsNullOrWhiteSpace(envelopeJson) || envelopeJson.Length > E2eeCrypto.MaxEnvelopeLength ||
            chainKey.Length != ChainKeyLength || !E2eeCrypto.IsValidSigningPublicKey(senderSigningPublicKey))
        {
            return null;
        }

        byte[]? messageKey = null;
        try
        {
            var envelope = JsonSerializer.Deserialize<E2eeV2Envelope>(envelopeJson, JsonOptions);
            if (envelope is not { Version: Version, Counter: >= 0 and < MaxCounter } ||
                envelope.SenderUserId != senderUserId || envelope.SenderDeviceId != senderDeviceId ||
                string.IsNullOrWhiteSpace(envelope.Signature))
            {
                return null;
            }

            using var verifier = ECDsa.Create();
            verifier.ImportSubjectPublicKeyInfo(Convert.FromBase64String(senderSigningPublicKey!), out _);
            if (!verifier.VerifyData(
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope with { Signature = null }, JsonOptions)),
                    Convert.FromBase64String(envelope.Signature),
                    HashAlgorithmName.SHA256))
            {
                return null;
            }

            var context = new E2eeSenderKeyContext(conversationId, senderUserId, senderDeviceId, envelope.KeyId, kind);
            var nonce = Convert.FromBase64String(envelope.Nonce);
            var ciphertext = Convert.FromBase64String(envelope.Ciphertext);
            var tag = Convert.FromBase64String(envelope.Tag);
            if (nonce.Length != 12 || tag.Length != 16)
            {
                return null;
            }

            messageKey = MessageKey(chainKey);
            var plaintext = new byte[ciphertext.Length];
            using var cipher = new AesGcm(messageKey, 16);
            cipher.Decrypt(nonce, ciphertext, tag, plaintext, MessageAad(context, envelope.Counter));
            var text = Encoding.UTF8.GetString(plaintext);
            CryptographicOperations.ZeroMemory(plaintext);
            return text;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or CryptographicException or ArgumentException or PlatformNotSupportedException)
        {
            return null;
        }
        finally
        {
            Zero(messageKey);
        }
    }

    private static byte[] MessageKey(ReadOnlySpan<byte> chainKey) => HMACSHA256.HashData(chainKey, [0x01]);

    private static byte[] ShareContext(E2eeSenderKeyContext context, Guid recipientDeviceId) =>
        Encoding.UTF8.GetBytes(
            $"inferno-e2ee-v2-share|{context.Kind}|{context.ConversationId:N}|{context.SenderUserId:N}|{context.SenderDeviceId:N}|{context.KeyId:N}|{recipientDeviceId:N}");

    private static byte[] MessageAad(E2eeSenderKeyContext context, int counter) =>
        Encoding.UTF8.GetBytes(
            $"inferno-e2ee-v2-message|{context.Kind}|{context.ConversationId:N}|{context.SenderUserId:N}|{context.SenderDeviceId:N}|{context.KeyId:N}|{counter}");

    private static void Zero(byte[]? value)
    {
        if (value is not null)
        {
            CryptographicOperations.ZeroMemory(value);
        }
    }
}

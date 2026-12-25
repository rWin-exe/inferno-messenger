using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Inferno.Shared.Voice;

namespace Inferno.Shared.Crypto;

/// <param name="SessionId">The member's voice session (see <c>VoicePeerDto.SessionId</c>).</param>
public sealed record VoiceRosterEntry(Guid UserId, Guid DeviceId, string PublicKey, Guid SessionId = default);

/// <param name="RequestNonce">
/// The nonce of the key request the leader answered with this envelope, or
/// null for a key it handed out on its own (a new epoch).
/// </param>
public sealed record VoiceKeyUnwrapResult(
    Guid ChannelId,
    Guid Epoch,
    long CreatedAtUnixMs,
    string RosterHash,
    Guid SenderUserId,
    Guid SenderDeviceId,
    byte[] Key,
    string? RequestNonce = null);

public static class VoiceE2eeCrypto
{
    public const int MaxEnvelopeLength = 4096;
    private const string KeyPurpose = "voice-epoch";
    /// <summary>The short name of the epoch a frame belongs to (<see cref="EpochTag"/>).</summary>
    public const int FrameEpochTagSize = 2;
    public const int FrameTagSize = 16;
    public const int FrameOverhead = FrameEpochTagSize + FrameTagSize;

    private static readonly byte[] EpochTagLabel = "inferno-voice-epoch-tag"u8.ToArray();
    private static readonly byte[] FrameKeyLabel = "inferno-voice-frame-key"u8.ToArray();
    private static readonly byte[] FrameAadLabel = "inferno-voice-frame-v2"u8.ToArray();

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static int MaxFrameOpusSize => VoiceProtocol.MaxAudioPayloadSize - FrameOverhead;

    /// <summary>Length of a key request nonce: 16 random bytes as lowercase hex.</summary>
    public const int RequestNonceLength = 32;

    /// <summary>
    /// A fresh nonce for a key request. The leader signs it into the envelope
    /// it answers with, which proves the key is current: an envelope signed
    /// before the request cannot carry it. A device that sees a leader device
    /// for the first time has nothing else to tell a current key from one the
    /// server recorded earlier and hands out again.
    /// </summary>
    public static string NewRequestNonce() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public static bool IsValidRequestNonce(string? nonce) =>
        nonce is { Length: RequestNonceLength } &&
        nonce.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static string ComputeRosterHash(IEnumerable<VoiceRosterEntry> entries)
    {
        var canonical = string.Join(
            '\n',
            entries
                .Where(entry => entry.DeviceId != Guid.Empty && !string.IsNullOrWhiteSpace(entry.PublicKey))
                .GroupBy(entry => entry.DeviceId)
                .Select(group => group.First())
                .OrderBy(entry => entry.UserId)
                .ThenBy(entry => entry.DeviceId)
                .Select(entry => $"{entry.UserId:N}:{entry.SessionId:N}:{entry.DeviceId:N}:{entry.PublicKey}"));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    /// <summary>
    /// The group key of an epoch sealed for one device (<see cref="HybridKem"/>)
    /// and signed by the leader device that hands it out.
    /// </summary>
    public static string WrapKey(
        ReadOnlySpan<byte> groupKey,
        Guid channelId,
        Guid epoch,
        long createdAtUnixMs,
        string rosterHash,
        Guid senderUserId,
        Guid senderDeviceId,
        Guid recipientDeviceId,
        HybridRecipient recipient,
        string senderSigningPrivateKey,
        string? requestNonce = null)
    {
        if (groupKey.Length != 32)
        {
            throw new E2eeException("The voice key must be 32 bytes.", E2eeErrorCodes.Internal);
        }

        if (channelId == Guid.Empty || epoch == Guid.Empty || senderUserId == Guid.Empty ||
            senderDeviceId == Guid.Empty || recipientDeviceId == Guid.Empty)
        {
            throw new E2eeException("The voice key envelope identifiers are invalid.", E2eeErrorCodes.Internal);
        }

        if (rosterHash.Length != 64)
        {
            throw new E2eeException("The voice roster hash is invalid.", E2eeErrorCodes.Internal);
        }

        if (requestNonce is not null && !IsValidRequestNonce(requestNonce))
        {
            throw new E2eeException("The voice key request nonce is invalid.", E2eeErrorCodes.Internal);
        }

        var box = HybridKem.Seal(
            groupKey,
            recipient,
            KeyPurpose,
            BuildKeyContext(
                channelId,
                epoch,
                createdAtUnixMs,
                rosterHash,
                senderUserId,
                senderDeviceId,
                recipientDeviceId,
                requestNonce));
        var envelope = new VoiceKeyEnvelope(
            channelId,
            epoch,
            createdAtUnixMs,
            rosterHash,
            senderUserId,
            senderDeviceId,
            recipientDeviceId,
            Convert.ToBase64String(box),
            null,
            requestNonce);

        using var signingKey = ECDsa.Create();
        signingKey.ImportPkcs8PrivateKey(Convert.FromBase64String(senderSigningPrivateKey), out _);
        var signature = signingKey.SignData(
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope, JsonOptions)),
            HashAlgorithmName.SHA256);
        var json = JsonSerializer.Serialize(envelope with { Signature = Convert.ToBase64String(signature) }, JsonOptions);
        if (json.Length > MaxEnvelopeLength)
        {
            throw new E2eeException("The voice key envelope is too large.", E2eeErrorCodes.Internal);
        }

        return json;
    }

    public static VoiceKeyUnwrapResult? TryUnwrapKey(
        string? envelopeJson,
        Guid expectedChannelId,
        Guid expectedSenderUserId,
        Guid expectedSenderDeviceId,
        string? senderSigningPublicKey,
        Guid recipientDeviceId,
        HybridKeys keys)
    {
        if (string.IsNullOrWhiteSpace(envelopeJson) ||
            envelopeJson.Length > MaxEnvelopeLength ||
            string.IsNullOrWhiteSpace(senderSigningPublicKey))
        {
            return null;
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<VoiceKeyEnvelope>(envelopeJson, JsonOptions);
            if (envelope is null ||
                envelope.ChannelId != expectedChannelId ||
                envelope.SenderUserId != expectedSenderUserId ||
                envelope.SenderDeviceId != expectedSenderDeviceId ||
                envelope.RecipientDeviceId != recipientDeviceId ||
                envelope.Epoch == Guid.Empty ||
                envelope.CreatedAtUnixMs <= 0 ||
                envelope.RosterHash is not { Length: 64 } ||
                string.IsNullOrWhiteSpace(envelope.Box) ||
                string.IsNullOrWhiteSpace(envelope.Signature) ||
                (envelope.RequestNonce is not null && !IsValidRequestNonce(envelope.RequestNonce)))
            {
                return null;
            }

            using (var verifier = ECDsa.Create())
            {
                verifier.ImportSubjectPublicKeyInfo(Convert.FromBase64String(senderSigningPublicKey), out _);
                if (!verifier.VerifyData(
                        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope with { Signature = null }, JsonOptions)),
                        Convert.FromBase64String(envelope.Signature),
                        HashAlgorithmName.SHA256))
                {
                    return null;
                }
            }

            var key = HybridKem.TryOpen(
                Convert.FromBase64String(envelope.Box),
                keys,
                KeyPurpose,
                BuildKeyContext(
                    envelope.ChannelId,
                    envelope.Epoch,
                    envelope.CreatedAtUnixMs,
                    envelope.RosterHash,
                    envelope.SenderUserId,
                    envelope.SenderDeviceId,
                    envelope.RecipientDeviceId,
                    envelope.RequestNonce),
                32);
            if (key is not { Length: 32 })
            {
                if (key is not null)
                {
                    CryptographicOperations.ZeroMemory(key);
                }

                return null;
            }

            return new VoiceKeyUnwrapResult(
                envelope.ChannelId,
                envelope.Epoch,
                envelope.CreatedAtUnixMs,
                envelope.RosterHash,
                envelope.SenderUserId,
                envelope.SenderDeviceId,
                key,
                envelope.RequestNonce);
        }
        catch (Exception exception) when (exception is FormatException or JsonException or CryptographicException or ArgumentException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// The name of an epoch on the wire: two bytes of SHA-256 over its id.
    /// Two epochs alive at the same time rarely share one; a receiver then
    /// tries both keys.
    /// </summary>
    public static ushort EpochTag(Guid epoch)
    {
        Span<byte> input = stackalloc byte[EpochTagLabel.Length + 16];
        EpochTagLabel.CopyTo(input);
        epoch.TryWriteBytes(input[EpochTagLabel.Length..]);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        return BinaryPrimitives.ReadUInt16BigEndian(hash);
    }

    /// <summary>
    /// The key one sender seals its frames with in one epoch: HKDF-SHA-256 of
    /// the epoch key, bound to room, epoch and sender. Every sender numbers
    /// its frames without repeating a number (a new session brings a new
    /// epoch), so the nonce is the frame number and nothing random travels
    /// with the frame. Created once per epoch and sender and reused;
    /// <see cref="AesGcm"/> is not thread-safe.
    /// </summary>
    public static AesGcm CreateFrameCipher(ReadOnlySpan<byte> epochKey, Guid channelId, Guid epoch, Guid senderUserId)
    {
        if (epochKey.Length != 32)
        {
            throw new E2eeException("The voice key is invalid.", E2eeErrorCodes.Internal);
        }

        Span<byte> salt = stackalloc byte[48];
        channelId.TryWriteBytes(salt[..16]);
        epoch.TryWriteBytes(salt.Slice(16, 16));
        senderUserId.TryWriteBytes(salt.Slice(32, 16));
        Span<byte> key = stackalloc byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, epochKey, key, salt, FrameKeyLabel);
        try
        {
            return new AesGcm(key, FrameTagSize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>Seals one Opus frame: epoch tag · ciphertext · tag.</summary>
    public static byte[] EncryptFrame(
        AesGcm frameCipher,
        Guid channelId,
        Guid epoch,
        Guid senderUserId,
        long sequence,
        ReadOnlySpan<byte> opusPayload)
    {
        if (channelId == Guid.Empty || epoch == Guid.Empty || senderUserId == Guid.Empty ||
            sequence is < 0 or > VoiceProtocol.MaxSequence)
        {
            throw new E2eeException("The voice frame metadata is invalid.", E2eeErrorCodes.Internal);
        }

        if (opusPayload.Length == 0 || opusPayload.Length > MaxFrameOpusSize)
        {
            throw new E2eeException("The voice frame is too large.", E2eeErrorCodes.Internal);
        }

        var frame = new byte[FrameOverhead + opusPayload.Length];
        var span = frame.AsSpan();
        BinaryPrimitives.WriteUInt16BigEndian(span, EpochTag(epoch));
        Span<byte> nonce = stackalloc byte[12];
        Span<byte> aad = stackalloc byte[FrameAadLabel.Length + 56];
        FrameNonce(sequence, nonce);
        FrameAad(channelId, epoch, senderUserId, sequence, aad);
        frameCipher.Encrypt(
            nonce,
            opusPayload,
            span.Slice(FrameEpochTagSize, opusPayload.Length),
            span[^FrameTagSize..],
            aad);
        return frame;
    }

    public static bool TryReadEpochTag(ReadOnlySpan<byte> frame, out ushort tag)
    {
        tag = 0;
        if (frame.Length < FrameOverhead + 1)
        {
            return false;
        }

        tag = BinaryPrimitives.ReadUInt16BigEndian(frame);
        return true;
    }

    public static bool TryDecryptFrame(
        ReadOnlySpan<byte> frame,
        AesGcm frameCipher,
        Guid channelId,
        Guid epoch,
        Guid senderUserId,
        long sequence,
        Span<byte> plaintext,
        out int plaintextLength)
    {
        plaintextLength = 0;
        if (frame.Length < FrameOverhead + 1 || sequence is < 0 or > VoiceProtocol.MaxSequence)
        {
            return false;
        }

        var cipherLength = frame.Length - FrameOverhead;
        if (plaintext.Length < cipherLength)
        {
            return false;
        }

        Span<byte> nonce = stackalloc byte[12];
        Span<byte> aad = stackalloc byte[FrameAadLabel.Length + 56];
        FrameNonce(sequence, nonce);
        FrameAad(channelId, epoch, senderUserId, sequence, aad);
        try
        {
            frameCipher.Decrypt(
                nonce,
                frame.Slice(FrameEpochTagSize, cipherLength),
                frame[^FrameTagSize..],
                plaintext[..cipherLength],
                aad);
            plaintextLength = cipherLength;
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Four zero bytes and the frame number: unique per sender key.</summary>
    private static void FrameNonce(long sequence, Span<byte> nonce)
    {
        nonce[..4].Clear();
        BinaryPrimitives.WriteInt64BigEndian(nonce[4..], sequence);
    }

    private static void FrameAad(Guid channelId, Guid epoch, Guid senderUserId, long sequence, Span<byte> aad)
    {
        FrameAadLabel.CopyTo(aad);
        var offset = FrameAadLabel.Length;
        channelId.TryWriteBytes(aad.Slice(offset, 16));
        epoch.TryWriteBytes(aad.Slice(offset + 16, 16));
        senderUserId.TryWriteBytes(aad.Slice(offset + 32, 16));
        BinaryPrimitives.WriteInt64BigEndian(aad.Slice(offset + 48, 8), sequence);
    }

    private static byte[] BuildKeyContext(
        Guid channelId,
        Guid epoch,
        long createdAtUnixMs,
        string rosterHash,
        Guid senderUserId,
        Guid senderDeviceId,
        Guid recipientDeviceId,
        string? requestNonce) =>
        Encoding.UTF8.GetBytes(
            $"{channelId:N}:{epoch:N}:{createdAtUnixMs}:{rosterHash}:{senderUserId:N}:{senderDeviceId:N}:{recipientDeviceId:N}" +
            (requestNonce is null ? string.Empty : $":request:{requestNonce}"));

    private sealed record VoiceKeyEnvelope(
        Guid ChannelId,
        Guid Epoch,
        long CreatedAtUnixMs,
        string RosterHash,
        Guid SenderUserId,
        Guid SenderDeviceId,
        Guid RecipientDeviceId,
        string Box,
        string? Signature,
        string? RequestNonce = null);
}

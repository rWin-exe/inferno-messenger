using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Inferno.Shared.Crypto;

/// <summary>
/// The images of a screen share, sealed with a key derived from the voice
/// epoch of the call: only the members of the call open them, the server
/// stores and relays ciphertext. A frame names its epoch and carries a
/// sequence number that only grows, so a server cannot show an earlier
/// image of the share as the current one.
/// </summary>
/// <remarks>
/// Layout: version (1) · epoch (16) · sequence (8, big endian) · nonce (12) ·
/// ciphertext · tag (16). The key is HKDF-SHA-256 of the epoch key, bound to
/// the channel and the epoch and separated from the audio by its own label;
/// channel, sender, epoch and sequence are associated data.
/// </remarks>
public static class ScreenFrameCrypto
{
    public const byte Version = 1;
    public const int EpochSize = 16;
    public const int SequenceSize = 8;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int HeaderSize = 1 + EpochSize + SequenceSize + NonceSize;
    public const int Overhead = HeaderSize + TagSize;

    private static readonly byte[] KeyLabel = "inferno-screen-frame-key"u8.ToArray();
    private static readonly byte[] AadLabel = "inferno-screen-frame"u8.ToArray();

    /// <exception cref="E2eeException">Key, metadata or image are not usable.</exception>
    public static byte[] Seal(
        ReadOnlySpan<byte> epochKey,
        Guid channelId,
        Guid epoch,
        Guid senderUserId,
        long sequence,
        ReadOnlySpan<byte> image)
    {
        if (epochKey.Length != 32)
        {
            throw new E2eeException("The voice key is invalid.", E2eeErrorCodes.Internal);
        }

        if (channelId == Guid.Empty || epoch == Guid.Empty || senderUserId == Guid.Empty || sequence < 0 || image.Length == 0)
        {
            throw new E2eeException("The screen frame metadata is invalid.", E2eeErrorCodes.Internal);
        }

        var frame = new byte[HeaderSize + image.Length + TagSize];
        var span = frame.AsSpan();
        span[0] = Version;
        epoch.TryWriteBytes(span.Slice(1, EpochSize));
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(1 + EpochSize, SequenceSize), sequence);
        var nonce = span.Slice(1 + EpochSize + SequenceSize, NonceSize);
        RandomNumberGenerator.Fill(nonce);

        var key = FrameKey(epochKey, channelId, epoch);
        try
        {
            using var cipher = new AesGcm(key, TagSize);
            cipher.Encrypt(
                nonce,
                image,
                span.Slice(HeaderSize, image.Length),
                span.Slice(HeaderSize + image.Length, TagSize),
                Aad(channelId, epoch, senderUserId, sequence));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        return frame;
    }

    /// <summary>Epoch and sequence of a frame, read without opening it.</summary>
    public static bool TryReadHeader(ReadOnlySpan<byte> frame, out Guid epoch, out long sequence)
    {
        epoch = Guid.Empty;
        sequence = -1;
        if (frame.Length <= Overhead || frame[0] != Version)
        {
            return false;
        }

        epoch = new Guid(frame.Slice(1, EpochSize));
        sequence = BinaryPrimitives.ReadInt64BigEndian(frame.Slice(1 + EpochSize, SequenceSize));
        return epoch != Guid.Empty && sequence >= 0;
    }

    /// <summary>The image, or null if the frame does not open with this key, channel and sender.</summary>
    public static byte[]? TryOpen(ReadOnlySpan<byte> frame, ReadOnlySpan<byte> epochKey, Guid channelId, Guid senderUserId)
    {
        if (epochKey.Length != 32 || !TryReadHeader(frame, out var epoch, out var sequence))
        {
            return null;
        }

        var image = new byte[frame.Length - Overhead];
        var key = FrameKey(epochKey, channelId, epoch);
        try
        {
            using var cipher = new AesGcm(key, TagSize);
            cipher.Decrypt(
                frame.Slice(1 + EpochSize + SequenceSize, NonceSize),
                frame.Slice(HeaderSize, image.Length),
                frame.Slice(HeaderSize + image.Length, TagSize),
                image,
                Aad(channelId, epoch, senderUserId, sequence));
            return image;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(image);
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>Whether <paramref name="frame"/> has the shape of a sealed frame (all a server can check).</summary>
    public static bool IsWellFormed(ReadOnlySpan<byte> frame) => TryReadHeader(frame, out _, out _);

    private static byte[] FrameKey(ReadOnlySpan<byte> epochKey, Guid channelId, Guid epoch)
    {
        Span<byte> salt = stackalloc byte[32];
        channelId.TryWriteBytes(salt[..16]);
        epoch.TryWriteBytes(salt[16..]);
        var key = new byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, epochKey, key, salt, KeyLabel);
        return key;
    }

    private static byte[] Aad(Guid channelId, Guid epoch, Guid senderUserId, long sequence)
    {
        var aad = new byte[AadLabel.Length + 16 * 3 + 8];
        var span = aad.AsSpan();
        AadLabel.CopyTo(span);
        var offset = AadLabel.Length;
        channelId.TryWriteBytes(span.Slice(offset, 16));
        epoch.TryWriteBytes(span.Slice(offset + 16, 16));
        senderUserId.TryWriteBytes(span.Slice(offset + 32, 16));
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(offset + 48, 8), sequence);
        return aad;
    }
}

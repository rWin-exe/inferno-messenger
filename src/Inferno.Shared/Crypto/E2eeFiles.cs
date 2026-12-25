using System.Security.Cryptography;
using System.Text;

namespace Inferno.Shared.Crypto;

/// <summary>
/// What a message says about one of its encrypted attachments: the file's
/// key, real name, size and SHA-256. Only the signed payload carries it.
/// </summary>
public sealed record E2eeFileInfo(
    Guid AttachmentId,
    string FileName,
    string Key,
    string Sha256,
    long Size);

/// <param name="Nonce">
/// The sender's client nonce for this message. Signed together with the text,
/// so a server cannot present the envelope as a different message.
/// </param>
/// <param name="SentAtUnixMs">The sender's clock when the message was encrypted.</param>
/// <param name="Files">The keys of the message's attachments.</param>
/// <param name="Revision">
/// Null for the message as first sent; 1, 2, … for its edits. An edit keeps
/// <paramref name="Nonce"/>, <paramref name="SentAtUnixMs"/> and
/// <paramref name="Files"/> of the message it replaces, so it belongs to
/// exactly that message, and a lower revision never replaces a higher one.
/// </param>
/// <param name="EditedAtUnixMs">The editor's clock at the edit; set exactly when <paramref name="Revision"/> is.</param>
/// <remarks>
/// Every message carries <paramref name="Nonce"/> and
/// <paramref name="SentAtUnixMs"/>; a payload without them is not one
/// (only texts the app shows in place of a message lack them).
/// </remarks>
public sealed record E2eeWhisperPayload(
    string Text,
    IReadOnlyList<E2eeFileInfo>? Files = null,
    string? Nonce = null,
    long? SentAtUnixMs = null,
    int? Revision = null,
    long? EditedAtUnixMs = null,
    int? ExpiresInSeconds = null)
{
    /// <summary>A payload the app made for a message (not a text shown in place of one).</summary>
    public bool IsMessage => Nonce is not null && SentAtUnixMs is not null;

    /// <summary>The edit that replaces this payload with <paramref name="text"/>.</summary>
    public E2eeWhisperPayload EditedTo(string text, DateTimeOffset editedAt) =>
        this with
        {
            Text = text,
            Revision = (Revision ?? 0) + 1,
            EditedAtUnixMs = editedAt.ToUnixTimeMilliseconds()
        };
}

public enum E2eeMessageBinding
{
    /// <summary>The envelope belongs to exactly this message.</summary>
    Bound,

    /// <summary>
    /// The envelope was made for another message (different nonce) or at a
    /// very different time: the server replayed or moved it.
    /// </summary>
    Mismatch
}

public static class E2eeMessageBindingCheck
{
    /// <summary>
    /// Generous enough for skewed device clocks and retries after a long
    /// offline period, small enough that an old envelope cannot be passed off
    /// as a new message.
    /// </summary>
    public static readonly TimeSpan MaxClockDifference = TimeSpan.FromHours(48);

    public static E2eeMessageBinding Check(
        E2eeWhisperPayload payload,
        string? serverNonce,
        DateTimeOffset serverSentAt)
    {
        if (payload.Nonce is null || !string.Equals(payload.Nonce, serverNonce, StringComparison.Ordinal))
        {
            return E2eeMessageBinding.Mismatch;
        }

        if (payload.SentAtUnixMs is not { } sentAt)
        {
            return E2eeMessageBinding.Mismatch;
        }

        // Compared as plain numbers: the value comes from the payload, and
        // DateTimeOffset.FromUnixTimeMilliseconds throws for one that is out
        // of range.
        var difference = Math.Abs((decimal)serverSentAt.ToUnixTimeMilliseconds() - sentAt);
        return difference > (decimal)MaxClockDifference.TotalMilliseconds
            ? E2eeMessageBinding.Mismatch
            : E2eeMessageBinding.Bound;
    }
}

/// <summary>
/// End-to-end encryption of attachments: one random key per file and the
/// file in blocks (<see cref="ChunkedAead"/>), read and written as streams,
/// so a large file is never whole in memory. The blocks are bound to the
/// conversation and the file's real name.
/// </summary>
/// <remarks>Layout: one byte <see cref="FormatVersion"/>, then the blocks.</remarks>
public static class E2eeFileCrypto
{
    public const byte FormatVersion = 2;

    /// <summary>Length of the encrypted upload for a file of <paramref name="plaintextLength"/> bytes.</summary>
    public static long EncryptedLength(long plaintextLength) => 1 + ChunkedAead.EncryptedLength(plaintextLength);

    /// <summary>
    /// Encrypts <paramref name="plaintext"/> into <paramref name="ciphertext"/>
    /// with a new key. The returned info has no attachment ID yet (the server
    /// assigns it on upload).
    /// </summary>
    public static async Task<E2eeFileInfo> EncryptAsync(
        Stream plaintext,
        Stream ciphertext,
        Guid conversationId,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        var key = RandomNumberGenerator.GetBytes(ChunkedAead.KeySize);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await ciphertext.WriteAsync(new[] { FormatVersion }, cancellationToken);
            var size = await ChunkedAead.EncryptAsync(
                plaintext, ciphertext, key, AssociatedData(conversationId, fileName), hash, cancellationToken);
            return new E2eeFileInfo(
                Guid.Empty,
                fileName,
                Convert.ToBase64String(key),
                Convert.ToHexStringLower(hash.GetHashAndReset()),
                size);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// Decrypts <paramref name="ciphertext"/> into <paramref name="plaintext"/>.
    /// True only when every block opened and the result is the file the
    /// sender signed (size and SHA-256); otherwise whatever was written must
    /// be thrown away.
    /// </summary>
    public static async Task<bool> DecryptAsync(
        Stream ciphertext,
        Stream plaintext,
        Guid conversationId,
        string fileName,
        E2eeFileInfo info,
        CancellationToken cancellationToken = default)
    {
        byte[] key;
        try
        {
            key = Convert.FromBase64String(info.Key);
        }
        catch (FormatException)
        {
            return false;
        }

        try
        {
            if (key.Length != ChunkedAead.KeySize || info.Size < 0)
            {
                return false;
            }

            var version = new byte[1];
            if (await ciphertext.ReadAsync(version, cancellationToken) != 1 || version[0] != FormatVersion)
            {
                return false;
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var size = await ChunkedAead.DecryptAsync(
                ciphertext, plaintext, key, AssociatedData(conversationId, fileName), hash, cancellationToken);
            return size == info.Size &&
                   string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), info.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (CryptographicException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] AssociatedData(Guid conversationId, string fileName) =>
        Encoding.UTF8.GetBytes($"inferno-e2ee-file-v2|{conversationId:N}|{fileName}");
}

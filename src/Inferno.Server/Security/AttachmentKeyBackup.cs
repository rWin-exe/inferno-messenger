using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Inferno.Server.Security;

/// <summary>The keys of the attachment key ring, by role.</summary>
/// <param name="Archive">Decrypt-only keys restored from an earlier backup.</param>
public sealed record AttachmentKeySet(
    byte[]? Current,
    byte[]? Previous,
    byte[]? Next,
    IReadOnlyList<byte[]> Archive)
{
    public IEnumerable<byte[]> All =>
        new[] { Next, Current, Previous }.OfType<byte[]>().Concat(Archive);

    /// <summary>
    /// Short public identifiers of the keys (truncated SHA-256), so a backup
    /// can be compared with the key ring without the passphrase.
    /// </summary>
    public string Fingerprint() => string.Join(
        ';',
        Id(Current),
        Id(Previous),
        Id(Next),
        string.Join(',', Archive.Select(Id)));

    /// <summary>The identifiers of all keys listed in a fingerprint.</summary>
    public static IReadOnlySet<string> KeyIds(string fingerprint) => fingerprint
        .Split([';', ','], StringSplitOptions.RemoveEmptyEntries)
        .Where(id => id != "-")
        .ToHashSet(StringComparer.Ordinal);

    public static string Id(byte[]? key) =>
        key is null ? "-" : Convert.ToHexStringLower(SHA256.HashData(key).AsSpan(0, 8));
}

public sealed class AttachmentKeyBackupException(string message) : Exception(message);

/// <summary>
/// Passphrase-protected copy of the attachment key ring. Losing
/// <c>secrets/attachments.key*</c> used to make every stored attachment
/// unreadable; with a backup the keys can be restored.
/// </summary>
/// <remarks>
/// PBKDF2-HMAC-SHA256 (600,000 iterations) stretches the passphrase, and
/// AES-256-GCM seals the keys. The header – format, date, KDF parameters and
/// key fingerprint – is bound as associated data.
/// </remarks>
public static class AttachmentKeyBackup
{
    public const string Format = "inferno-attachment-keys";
    public const int Version = 1;
    public const int MinPassphraseLength = 10;
    public const int DefaultIterations = 600_000;
    public const string FileExtension = ".inferno-attachment-keys";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string Create(
        AttachmentKeySet keys,
        string passphrase,
        DateTimeOffset createdAt,
        int iterations = DefaultIterations)
    {
        if (passphrase.Length < MinPassphraseLength)
        {
            throw new AttachmentKeyBackupException(
                $"The passphrase must be at least {MinPassphraseLength} characters long.");
        }

        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var header = new Header(Format, Version, createdAt.ToUniversalTime(), "pbkdf2-sha256", iterations,
            Convert.ToBase64String(salt), Convert.ToBase64String(nonce), keys.Fingerprint());

        var payload = JsonSerializer.SerializeToUtf8Bytes(new Payload(
            Encode(keys.Current),
            Encode(keys.Previous),
            Encode(keys.Next),
            [.. keys.Archive.Select(key => Convert.ToBase64String(key))]));
        var key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, iterations, HashAlgorithmName.SHA256, 32);
        var ciphertext = new byte[payload.Length];
        var tag = new byte[16];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, payload, ciphertext, tag, AssociatedData(header));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(payload);
        }

        return JsonSerializer.Serialize(
            new Envelope(header, Convert.ToBase64String([.. ciphertext, .. tag])),
            JsonOptions);
    }

    /// <summary>The key fingerprint of a backup, readable without the passphrase.</summary>
    public static string? ReadFingerprint(string content)
    {
        try
        {
            return JsonSerializer.Deserialize<Envelope>(content, JsonOptions)?.Header?.Keys;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static AttachmentKeySet Open(string content, string passphrase)
    {
        Envelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<Envelope>(content, JsonOptions);
        }
        catch (JsonException)
        {
            envelope = null;
        }

        var header = envelope?.Header;
        // Salt and nonce are checked here as well: a file without them (cut
        // off, edited by hand) ended in an unhandled exception instead of
        // this message.
        if (header is null || envelope!.Ciphertext is null ||
            string.IsNullOrEmpty(header.Salt) || string.IsNullOrEmpty(header.Nonce) ||
            header.Format != Format || header.Version != Version || header.Kdf != "pbkdf2-sha256" ||
            header.Iterations is < 100_000 or > 10_000_000)
        {
            throw new AttachmentKeyBackupException("The file is not an Inferno attachment key backup.");
        }

        byte[] salt, nonce, sealedData;
        try
        {
            salt = Convert.FromBase64String(header.Salt);
            nonce = Convert.FromBase64String(header.Nonce);
            sealedData = Convert.FromBase64String(envelope.Ciphertext);
        }
        catch (FormatException)
        {
            throw new AttachmentKeyBackupException("The file is not an Inferno attachment key backup.");
        }

        if (salt.Length < 16 || nonce.Length != 12 || sealedData.Length < 16)
        {
            throw new AttachmentKeyBackupException("The file is not an Inferno attachment key backup.");
        }

        var key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, header.Iterations, HashAlgorithmName.SHA256, 32);
        var plaintext = new byte[sealedData.Length - 16];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, sealedData.AsSpan(0, plaintext.Length), sealedData.AsSpan(plaintext.Length), plaintext, AssociatedData(header));
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new AttachmentKeyBackupException("Wrong passphrase, or the backup was changed.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        try
        {
            var payload = JsonSerializer.Deserialize<Payload>(plaintext, JsonOptions)
                ?? throw new AttachmentKeyBackupException("The backup is damaged.");
            return ToKeySet(payload);
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            throw new AttachmentKeyBackupException("The backup is damaged.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static AttachmentKeySet ToKeySet(Payload payload)
    {
        var keys = new AttachmentKeySet(
            Decode(payload.Current),
            Decode(payload.Previous),
            Decode(payload.Next),
            [.. (payload.Archive ?? []).Select(value => Decode(value)!)]);
        if (keys.Current is null && keys.Next is null)
        {
            throw new AttachmentKeyBackupException("The backup contains no current key.");
        }

        return keys;
    }

    public static string SuggestedFileName(DateTimeOffset now) =>
        $"inferno-attachment-keys-{now.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}{FileExtension}";

    private static byte[] AssociatedData(Header header) => Encoding.UTF8.GetBytes(string.Join(
        '|',
        header.Format,
        header.Version.ToString(CultureInfo.InvariantCulture),
        header.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        header.Kdf,
        header.Iterations.ToString(CultureInfo.InvariantCulture),
        header.Salt,
        header.Nonce,
        header.Keys));

    private static string? Encode(byte[]? key) => key is null ? null : Convert.ToBase64String(key);

    private static byte[]? Decode(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var key = Convert.FromBase64String(value);
        if (key.Length != 32)
        {
            throw new AttachmentKeyBackupException("The backup is damaged.");
        }

        return key;
    }

    private sealed record Header(
        string Format,
        int Version,
        DateTimeOffset CreatedAt,
        string Kdf,
        int Iterations,
        string Salt,
        string Nonce,
        string Keys);

    private sealed record Envelope(Header? Header, string? Ciphertext);

    private sealed record Payload(string? Current, string? Previous, string? Next, string[]? Archive);
}

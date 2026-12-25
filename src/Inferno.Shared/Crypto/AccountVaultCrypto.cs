using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Inferno.Shared.Crypto;

/// <summary>One version of an account's vault key.</summary>
public sealed record VaultKey(int Version, byte[] Key);

/// <summary>
/// What every confirmed device of an account holds, and what the recovery
/// key opens: the account identity, every version of the vault key and the
/// recovery key itself.
/// </summary>
/// <param name="RecoveryKeyKept">The owner said the recovery key is kept somewhere safe (a new device need not ask again).</param>
public sealed record AccountKeyBundle(
    string IdentityPrivateKey,
    IReadOnlyList<VaultKey> VaultKeys,
    string RecoveryKey,
    bool RecoveryKeyKept = false)
{
    /// <summary>The newest vault key.</summary>
    public VaultKey CurrentVaultKey => VaultKeys.MaxBy(key => key.Version)!;
}

/// <summary>Which sender key a vault entry holds; all of it is bound to the entry.</summary>
/// <param name="UserId">The account whose vault it is.</param>
/// <param name="Kind">"whisper" or "room", as in <see cref="E2eeSenderKeyContext"/>.</param>
public sealed record VaultEntryRef(
    Guid UserId,
    Guid ConversationId,
    Guid SenderUserId,
    Guid SenderDeviceId,
    Guid KeyId,
    string Kind);

/// <summary>
/// The vault of an account: the sender keys its devices made or received,
/// kept on the server under a key only the account's devices hold, so that
/// every confirmed device reads the whole history.
/// <para>
/// <b>Vault key.</b> 32 random bytes per version. It travels with the
/// account's key bundle (device pairing, recovery). When a device is
/// removed, a device that holds the bundle makes a new version and seals it
/// for every remaining device (<see cref="HybridKem"/>), signed by the
/// account identity: the removed device cannot read what is added later,
/// and a server cannot slip in a key of its own.
/// </para>
/// <para>
/// <b>Entries.</b> A sender key sealed with AES-256-GCM under a vault key;
/// the account, conversation, sender, key and kind are bound to it.
/// </para>
/// <para>
/// <b>Records.</b> One document per kind (the account's verifications),
/// sealed with AES-256-GCM under a vault key and replaced as a whole; the
/// account, kind, revision and vault key version are bound to it, so that
/// a server can neither move a record to another account or kind nor hand
/// out an older revision as a newer one.
/// </para>
/// <para>
/// <b>Recovery key.</b> 160 random bits, shown as 32 Base32 characters. It
/// opens the recovery envelope on the server, which holds the whole key
/// bundle: a new device without any of the old ones takes over the account
/// with it. It is random and long, so a fast key derivation suffices: there
/// is nothing to guess.
/// </para>
/// </summary>
public static class AccountVaultCrypto
{
    public const int VaultKeyLength = 32;
    public const int RecoveryKeyBytes = 20;

    /// <summary>Base64 length of a vault entry (nonce, sealed sender key, tag).</summary>
    public const int EntryLength = (NonceLength + E2eeV2Crypto.ChainKeyLength + TagLength + 2) / 3 * 4;

    /// <summary>Longest accepted recovery envelope or key bundle.</summary>
    public const int MaxBundleLength = 16 * 1024;

    /// <summary>Longest accepted vault record: Base64 of nonce, sealed document and tag.</summary>
    public const int MaxRecordLength = 256 * 1024;

    /// <summary>Longest document a vault record holds.</summary>
    public const int MaxRecordPlaintextLength = MaxRecordLength / 4 * 3 - NonceLength - TagLength;

    /// <summary>Longest record kind; a kind is lowercase letters, digits and dashes.</summary>
    public const int MaxRecordKindLength = 32;

    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const string VaultKeyPurpose = "vault-key";
    private const string RecordPurpose = "inferno-vault-record-v1";

    /// <summary>Shortest vault record: Base64 of a nonce and a tag around an empty document.</summary>
    private const int MinRecordLength = (NonceLength + TagLength + 2) / 3 * 4;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static VaultKey NewVaultKey(int version) => new(version, RandomNumberGenerator.GetBytes(VaultKeyLength));

    /// <summary>A new recovery key, as the app shows it: eight groups of four characters.</summary>
    public static string NewRecoveryKey() => FormatRecoveryKey(Base32.Encode(RandomNumberGenerator.GetBytes(RecoveryKeyBytes)));

    /// <summary>
    /// A recovery key as typed: case, spaces and dashes do not matter, and
    /// the digits 0, 1 and 8 stand for O, I and B (Base32 has none of them).
    /// Null if it is no recovery key.
    /// </summary>
    public static string? NormalizeRecoveryKey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 128)
        {
            return null;
        }

        var normalized = new string(text
            .ToUpperInvariant()
            .Where(character => !char.IsWhiteSpace(character) && character != '-')
            .Select(character => character switch { '0' => 'O', '1' => 'I', '8' => 'B', _ => character })
            .ToArray());
        return Base32.Decode(normalized) is { Length: RecoveryKeyBytes } ? FormatRecoveryKey(normalized) : null;
    }

    private static string FormatRecoveryKey(string base32) =>
        string.Join('-', base32.Chunk(4).Select(chunk => new string(chunk)));

    /// <summary>Seals a sender key for the vault.</summary>
    public static string SealEntry(VaultKey key, VaultEntryRef entry, ReadOnlySpan<byte> chainKey)
    {
        if (chainKey.Length != E2eeV2Crypto.ChainKeyLength)
        {
            throw new ArgumentException("A sender key has 32 bytes.", nameof(chainKey));
        }

        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var sealedKey = new byte[NonceLength + chainKey.Length + TagLength];
        nonce.CopyTo(sealedKey, 0);
        using var aead = new AesGcm(key.Key, TagLength);
        aead.Encrypt(
            nonce,
            chainKey,
            sealedKey.AsSpan(NonceLength, chainKey.Length),
            sealedKey.AsSpan(NonceLength + chainKey.Length),
            EntryAad(entry, key.Version));
        return Convert.ToBase64String(sealedKey);
    }

    /// <summary>The sender key of a vault entry, or null if it was not sealed for this entry with this key.</summary>
    public static byte[]? TryOpenEntry(VaultKey key, VaultEntryRef entry, string? box)
    {
        if (box is not { Length: EntryLength })
        {
            return null;
        }

        try
        {
            var bytes = Convert.FromBase64String(box);
            var chainKey = new byte[E2eeV2Crypto.ChainKeyLength];
            using var aead = new AesGcm(key.Key, TagLength);
            aead.Decrypt(
                bytes.AsSpan(0, NonceLength),
                bytes.AsSpan(NonceLength, chainKey.Length),
                bytes.AsSpan(NonceLength + chainKey.Length),
                chainKey,
                EntryAad(entry, key.Version));
            return chainKey;
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Seals a document as revision <paramref name="revision"/> of the
    /// account's vault record of <paramref name="kind"/>, under
    /// <paramref name="key"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The kind or revision is none, or the document is too long.</exception>
    public static string SealRecord(VaultKey key, Guid userId, string kind, long revision, ReadOnlySpan<byte> plaintext)
    {
        if (!IsRecordKind(kind) || revision <= 0)
        {
            throw new ArgumentException("A record has a kind and a positive revision.", nameof(kind));
        }

        if (plaintext.Length > MaxRecordPlaintextLength)
        {
            throw new ArgumentException("The document is too long for a vault record.", nameof(plaintext));
        }

        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var sealedRecord = new byte[NonceLength + plaintext.Length + TagLength];
        nonce.CopyTo(sealedRecord, 0);
        using var aead = new AesGcm(key.Key, TagLength);
        aead.Encrypt(
            nonce,
            plaintext,
            sealedRecord.AsSpan(NonceLength, plaintext.Length),
            sealedRecord.AsSpan(NonceLength + plaintext.Length),
            RecordAad(userId, kind, revision, key.Version));
        return Convert.ToBase64String(sealedRecord);
    }

    /// <summary>
    /// The document of a vault record, or null if <paramref name="box"/> was
    /// not sealed under <paramref name="key"/> as exactly this revision of
    /// this account's record of this kind.
    /// </summary>
    public static byte[]? TryOpenRecord(VaultKey key, Guid userId, string kind, long revision, string? box)
    {
        if (!IsRecordKind(kind) || revision <= 0 || !IsRecordBox(box))
        {
            return null;
        }

        try
        {
            var bytes = Convert.FromBase64String(box!);
            if (bytes.Length < NonceLength + TagLength)
            {
                return null;
            }

            var plaintext = new byte[bytes.Length - NonceLength - TagLength];
            using var aead = new AesGcm(key.Key, TagLength);
            aead.Decrypt(
                bytes.AsSpan(0, NonceLength),
                bytes.AsSpan(NonceLength, plaintext.Length),
                bytes.AsSpan(NonceLength + plaintext.Length),
                plaintext,
                RecordAad(userId, kind, revision, key.Version));
            return plaintext;
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="box"/> can be a vault record: Base64 of the right length.</summary>
    public static bool IsRecordBox(string? box) =>
        box is { Length: >= MinRecordLength and <= MaxRecordLength } &&
        box.Length % 4 == 0 &&
        System.Buffers.Text.Base64.IsValid(box);

    /// <summary>A record kind: 1 to 32 lowercase letters, digits or dashes.</summary>
    public static bool IsRecordKind(string? kind) =>
        kind is { Length: > 0 and <= MaxRecordKindLength } &&
        kind.All(character => character is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');

    /// <summary>
    /// A vault key sealed for one device of the account, and the identity's
    /// signature over it: a device takes a vault key only from its account.
    /// </summary>
    public static (string Box, string Signature) SealVaultKey(
        VaultKey key,
        Guid userId,
        Guid deviceId,
        HybridRecipient device,
        string identityPrivateKey)
    {
        var box = Convert.ToBase64String(HybridKem.Seal(key.Key, device, VaultKeyPurpose, VaultKeyContext(userId, deviceId, key.Version)));
        return (box, AccountIdentityCrypto.Sign(identityPrivateKey, VaultKeyPurpose, VaultKeyStatement(userId, deviceId, key.Version, box)));
    }

    /// <summary>Whether the account's identity signed this sealed vault key for this device and version.</summary>
    public static bool IsSignedVaultKey(string? identityPublicKey, Guid userId, Guid deviceId, int version, string? box, string? signature) =>
        version > 0 &&
        box is { Length: > 0 and < 4096 } &&
        AccountIdentityCrypto.Verify(identityPublicKey, signature, VaultKeyPurpose, VaultKeyStatement(userId, deviceId, version, box));

    /// <summary>The vault key sealed for this device, if the account's identity signed it; null otherwise.</summary>
    public static VaultKey? TryOpenVaultKey(
        int version,
        string? box,
        string? signature,
        Guid userId,
        Guid deviceId,
        HybridKeys keys,
        string identityPublicKey)
    {
        if (!IsSignedVaultKey(identityPublicKey, userId, deviceId, version, box, signature))
        {
            return null;
        }

        try
        {
            var key = HybridKem.TryOpen(
                Convert.FromBase64String(box!), keys, VaultKeyPurpose, VaultKeyContext(userId, deviceId, version), VaultKeyLength);
            return key is { Length: VaultKeyLength } ? new VaultKey(version, key) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static byte[] SerializeBundle(AccountKeyBundle bundle) =>
        JsonSerializer.SerializeToUtf8Bytes(
            new StoredBundle(
                bundle.IdentityPrivateKey,
                [.. bundle.VaultKeys.Select(key => new StoredVaultKey(key.Version, Convert.ToBase64String(key.Key)))],
                bundle.RecoveryKey,
                bundle.RecoveryKeyKept),
            JsonOptions);

    /// <summary>A key bundle as <see cref="SerializeBundle"/> wrote it; null if it is none or a part is unusable.</summary>
    public static AccountKeyBundle? DeserializeBundle(ReadOnlySpan<byte> json)
    {
        try
        {
            var stored = JsonSerializer.Deserialize<StoredBundle>(json, JsonOptions);
            if (stored?.Identity is null ||
                AccountIdentityCrypto.PublicKeyOf(stored.Identity) is null ||
                NormalizeRecoveryKey(stored.Recovery) is not { } recovery ||
                stored.Vault is not { Count: > 0 } vault)
            {
                return null;
            }

            var keys = vault.Select(key => new VaultKey(key.Version, Convert.FromBase64String(key.Key))).ToArray();
            return keys.All(key => key.Version > 0 && key.Key.Length == VaultKeyLength) &&
                   keys.Select(key => key.Version).Distinct().Count() == keys.Length
                ? new AccountKeyBundle(stored.Identity, keys, recovery, stored.Kept ?? false)
                : null;
        }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The key bundle sealed under the recovery key it contains, for the server to keep.</summary>
    public static string SealRecovery(AccountKeyBundle bundle, Guid userId)
    {
        var key = RecoveryEncryptionKey(bundle.RecoveryKey, userId)
                  ?? throw new ArgumentException("The bundle holds no valid recovery key.", nameof(bundle));
        var plaintext = SerializeBundle(bundle);
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var sealedBundle = new byte[NonceLength + plaintext.Length + TagLength];
        try
        {
            nonce.CopyTo(sealedBundle, 0);
            using var aead = new AesGcm(key, TagLength);
            aead.Encrypt(
                nonce,
                plaintext,
                sealedBundle.AsSpan(NonceLength, plaintext.Length),
                sealedBundle.AsSpan(NonceLength + plaintext.Length),
                RecoveryAad(userId));
            return Convert.ToBase64String(sealedBundle);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>The key bundle of a recovery envelope; null if the recovery key does not open it.</summary>
    public static AccountKeyBundle? TryOpenRecovery(string? envelope, string? recoveryKey, Guid userId)
    {
        if (envelope is not { Length: > 0 and <= MaxBundleLength } ||
            RecoveryEncryptionKey(recoveryKey, userId) is not { } key)
        {
            return null;
        }

        byte[]? plaintext = null;
        try
        {
            var bytes = Convert.FromBase64String(envelope);
            if (bytes.Length <= NonceLength + TagLength)
            {
                return null;
            }

            plaintext = new byte[bytes.Length - NonceLength - TagLength];
            using var aead = new AesGcm(key, TagLength);
            aead.Decrypt(
                bytes.AsSpan(0, NonceLength),
                bytes.AsSpan(NonceLength, plaintext.Length),
                bytes.AsSpan(NonceLength + plaintext.Length),
                plaintext,
                RecoveryAad(userId));
            return DeserializeBundle(plaintext);
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException or ArgumentException)
        {
            return null;
        }
        finally
        {
            if (plaintext is not null)
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }

            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[]? RecoveryEncryptionKey(string? recoveryKey, Guid userId)
    {
        if (NormalizeRecoveryKey(recoveryKey) is not { } normalized ||
            Base32.Decode(normalized.Replace("-", string.Empty, StringComparison.Ordinal)) is not { } secret)
        {
            return null;
        }

        try
        {
            return HKDF.DeriveKey(
                HashAlgorithmName.SHA256,
                secret,
                32,
                userId.ToByteArray(bigEndian: true),
                "inferno-recovery-key"u8.ToArray());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    private static byte[] EntryAad(VaultEntryRef entry, int version) =>
        Encoding.UTF8.GetBytes(
            $"inferno-vault-entry|{entry.UserId:N}|{entry.ConversationId:N}|{entry.SenderUserId:N}|{entry.SenderDeviceId:N}|{entry.KeyId:N}|{entry.Kind}|{version}");

    private static byte[] RecordAad(Guid userId, string kind, long revision, int version) =>
        Encoding.UTF8.GetBytes(string.Create(
            CultureInfo.InvariantCulture,
            $"{RecordPurpose}|{userId:N}|{kind}|{revision}|{version}"));

    private static byte[] VaultKeyContext(Guid userId, Guid deviceId, int version) =>
        Encoding.UTF8.GetBytes($"{userId:N}|{deviceId:N}|{version}");

    private static byte[] VaultKeyStatement(Guid userId, Guid deviceId, int version, string box) =>
        Encoding.UTF8.GetBytes($"{userId:N}\n{deviceId:N}\n{version}\n{box}");

    private static byte[] RecoveryAad(Guid userId) => Encoding.UTF8.GetBytes($"inferno-recovery|{userId:N}");

    private sealed record StoredBundle(
        [property: JsonPropertyName("i")] string? Identity,
        [property: JsonPropertyName("v")] IReadOnlyList<StoredVaultKey>? Vault,
        [property: JsonPropertyName("r")] string? Recovery,
        [property: JsonPropertyName("c")] bool? Kept);

    private sealed record StoredVaultKey(
        [property: JsonPropertyName("n")] int Version,
        [property: JsonPropertyName("k")] string Key);
}

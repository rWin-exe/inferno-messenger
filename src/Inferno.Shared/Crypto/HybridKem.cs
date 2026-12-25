using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace Inferno.Shared.Crypto;

/// <summary>
/// The two public keys a device receives keys with, Base64: P-256 ECDH as
/// SubjectPublicKeyInfo and ML-KEM-768 in its standard encoding.
/// </summary>
public sealed record HybridRecipient(string EcdhPublicKey, string KemPublicKey);

/// <summary>The matching private keys, Base64: ECDH as PKCS#8, ML-KEM-768 as its 64-byte seed.</summary>
public sealed record HybridKeys(string EcdhPrivateKey, string KemPrivateKey);

/// <summary>
/// The one way Inferno hands a key to a device: sender keys, the account
/// identity for a new device and voice epoch keys all travel in a box
/// sealed with this.
/// <para>
/// A box is opened with a key derived from <b>two</b> secrets: an ECDH
/// exchange on P-256 with a fresh ephemeral key, and an ML-KEM-768
/// encapsulation (FIPS 203) to the device's KEM key. Whoever records the
/// traffic today and breaks P-256 with a quantum computer later still lacks
/// the second secret; whoever finds a flaw in ML-KEM still lacks the first.
/// </para>
/// <para>
/// HKDF-SHA-256 takes both secrets and a hash over everything else that
/// was exchanged: what the box is for, its context, both public keys of the
/// recipient, the ephemeral key and the KEM ciphertext. A box opened for
/// another purpose, context or device, or with a part swapped on the way,
/// yields another key and fails. Every box has its own key, so the AES-GCM
/// nonce is derived along with it.
/// </para>
/// Layout: ephemeral public key (91 bytes) · KEM ciphertext (1088) ·
/// AES-256-GCM ciphertext · tag (16).
/// </summary>
public static class HybridKem
{
    public const int KemPublicKeyLength = 1184;
    public const int KemCiphertextLength = 1088;
    private const int KemSecretLength = 32;
    private const int KemSeedLength = 64;
    private const int EcdhPublicKeyLength = 91;
    private const int TagLength = 16;
    private const int KeyLength = 32;
    private const int NonceLength = 12;

    /// <summary>Bytes a box adds to its content.</summary>
    public const int Overhead = EcdhPublicKeyLength + KemCiphertextLength + TagLength;

    /// <summary>Base64 length of a box around <paramref name="contentLength"/> bytes.</summary>
    public static int Base64Length(int contentLength) => (Overhead + contentLength + 2) / 3 * 4;

    public static E2eeKeyPair GenerateKemKeyPair()
    {
        var generator = new MLKemKeyPairGenerator();
        generator.Init(new MLKemKeyGenerationParameters(new SecureRandom(), MLKemParameters.ml_kem_768));
        var pair = generator.GenerateKeyPair();
        var seed = ((MLKemPrivateKeyParameters)pair.Private).GetSeed();
        try
        {
            return new E2eeKeyPair(
                Convert.ToBase64String(seed),
                Convert.ToBase64String(((MLKemPublicKeyParameters)pair.Public).GetEncoded()));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    public static bool IsValidKemPublicKey(string? publicKey) => TryReadKemPublicKey(publicKey) is not null;

    /// <summary>The public key that belongs to a KEM private key (its seed), or null.</summary>
    public static string? KemPublicKeyOf(string? privateKey)
    {
        try
        {
            return TryReadKemPrivateKey(privateKey) is { } key
                ? Convert.ToBase64String(key.GetPublicKey().GetEncoded())
                : null;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Seals <paramref name="content"/> for one device.</summary>
    /// <param name="purpose">What the box carries, e.g. "sender-key"; a box opens only for the same purpose.</param>
    /// <param name="context">Who and what the content belongs to; a box opens only with the same context.</param>
    /// <exception cref="E2eeException">The device's keys are not usable.</exception>
    public static byte[] Seal(
        ReadOnlySpan<byte> content,
        HybridRecipient recipient,
        string purpose,
        ReadOnlySpan<byte> context)
    {
        var kemKey = TryReadKemPublicKey(recipient.KemPublicKey);
        if (kemKey is null || !E2eeCrypto.IsValidPublicKey(recipient.EcdhPublicKey))
        {
            throw new E2eeException("The recipient device has no usable keys.", E2eeErrorCodes.NoUsableRecipient);
        }

        var recipientEcdh = Convert.FromBase64String(recipient.EcdhPublicKey);
        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var recipientKey = ECDiffieHellman.Create();
        recipientKey.ImportSubjectPublicKeyInfo(recipientEcdh, out _);
        var ephemeralPublic = ephemeral.ExportSubjectPublicKeyInfo();
        if (ephemeralPublic.Length != EcdhPublicKeyLength)
        {
            throw new E2eeException("The platform exported an unexpected P-256 key.", E2eeErrorCodes.Internal);
        }

        var classical = ephemeral.DeriveRawSecretAgreement(recipientKey.PublicKey);
        var encapsulator = new MLKemEncapsulator(MLKemParameters.ml_kem_768);
        encapsulator.Init(kemKey);
        var kemCiphertext = new byte[KemCiphertextLength];
        var postQuantum = new byte[KemSecretLength];
        byte[]? keyAndNonce = null;
        try
        {
            encapsulator.Encapsulate(kemCiphertext, 0, kemCiphertext.Length, postQuantum, 0, postQuantum.Length);
            keyAndNonce = Derive(
                classical, postQuantum, purpose, context, ephemeralPublic, recipientEcdh, kemCiphertext, kemKey.GetEncoded());

            var box = new byte[Overhead + content.Length];
            ephemeralPublic.CopyTo(box, 0);
            kemCiphertext.CopyTo(box, EcdhPublicKeyLength);
            using var aead = new AesGcm(keyAndNonce.AsSpan(0, KeyLength), TagLength);
            aead.Encrypt(
                keyAndNonce.AsSpan(KeyLength, NonceLength),
                content,
                box.AsSpan(EcdhPublicKeyLength + KemCiphertextLength, content.Length),
                box.AsSpan(box.Length - TagLength));
            return box;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(classical);
            CryptographicOperations.ZeroMemory(postQuantum);
            Zero(keyAndNonce);
        }
    }

    /// <summary>Opens a box with the device's two private keys; null if it is not for them, this purpose and this context.</summary>
    /// <param name="maxContentLength">Longest content accepted; a longer box is refused unread.</param>
    public static byte[]? TryOpen(
        ReadOnlySpan<byte> box,
        HybridKeys keys,
        string purpose,
        ReadOnlySpan<byte> context,
        int maxContentLength)
    {
        if (box.Length < Overhead || box.Length - Overhead > maxContentLength)
        {
            return null;
        }

        var kemKey = TryReadKemPrivateKey(keys.KemPrivateKey);
        if (kemKey is null || string.IsNullOrWhiteSpace(keys.EcdhPrivateKey))
        {
            return null;
        }

        var ephemeralPublic = box[..EcdhPublicKeyLength].ToArray();
        var kemCiphertext = box.Slice(EcdhPublicKeyLength, KemCiphertextLength).ToArray();
        var ciphertext = box[(EcdhPublicKeyLength + KemCiphertextLength)..^TagLength];
        var tag = box[^TagLength..];
        if (!E2eeCrypto.IsP256EcdhPublicKey(ephemeralPublic))
        {
            return null;
        }

        byte[]? classical = null;
        byte[]? postQuantum = null;
        byte[]? keyAndNonce = null;
        try
        {
            using var own = ECDiffieHellman.Create();
            own.ImportPkcs8PrivateKey(Convert.FromBase64String(keys.EcdhPrivateKey), out _);
            using var ephemeral = ECDiffieHellman.Create();
            ephemeral.ImportSubjectPublicKeyInfo(ephemeralPublic, out _);
            classical = own.DeriveRawSecretAgreement(ephemeral.PublicKey);

            var decapsulator = new MLKemDecapsulator(MLKemParameters.ml_kem_768);
            decapsulator.Init(kemKey);
            postQuantum = new byte[KemSecretLength];
            decapsulator.Decapsulate(kemCiphertext, 0, kemCiphertext.Length, postQuantum, 0, postQuantum.Length);

            keyAndNonce = Derive(
                classical,
                postQuantum,
                purpose,
                context,
                ephemeralPublic,
                own.ExportSubjectPublicKeyInfo(),
                kemCiphertext,
                kemKey.GetPublicKey().GetEncoded());
            var content = new byte[ciphertext.Length];
            try
            {
                using var aead = new AesGcm(keyAndNonce.AsSpan(0, KeyLength), TagLength);
                aead.Decrypt(keyAndNonce.AsSpan(KeyLength, NonceLength), ciphertext, tag, content);
                return content;
            }
            catch (CryptographicException)
            {
                CryptographicOperations.ZeroMemory(content);
                return null;
            }
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException or ArgumentException or InvalidOperationException or PlatformNotSupportedException)
        {
            return null;
        }
        finally
        {
            Zero(classical);
            Zero(postQuantum);
            Zero(keyAndNonce);
        }
    }

    /// <summary>
    /// AES key and nonce out of both secrets, bound to everything that was
    /// exchanged: changing any part yields another key.
    /// </summary>
    private static byte[] Derive(
        ReadOnlySpan<byte> classical,
        ReadOnlySpan<byte> postQuantum,
        string purpose,
        ReadOnlySpan<byte> context,
        ReadOnlySpan<byte> ephemeralPublicKey,
        ReadOnlySpan<byte> recipientEcdhPublicKey,
        ReadOnlySpan<byte> kemCiphertext,
        ReadOnlySpan<byte> recipientKemPublicKey)
    {
        if (string.IsNullOrWhiteSpace(purpose))
        {
            throw new ArgumentException("A box needs a purpose.", nameof(purpose));
        }

        var secrets = new byte[classical.Length + postQuantum.Length];
        classical.CopyTo(secrets);
        postQuantum.CopyTo(secrets.AsSpan(classical.Length));
        using var transcript = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        transcript.AppendData("inferno-hybrid-kem\n"u8);
        AppendWithLength(transcript, Encoding.UTF8.GetBytes(purpose));
        AppendWithLength(transcript, context);
        AppendWithLength(transcript, ephemeralPublicKey);
        AppendWithLength(transcript, recipientEcdhPublicKey);
        AppendWithLength(transcript, kemCiphertext);
        AppendWithLength(transcript, recipientKemPublicKey);
        try
        {
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, secrets, KeyLength + NonceLength, salt: [], transcript.GetHashAndReset());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secrets);
        }
    }

    private static void AppendWithLength(IncrementalHash hash, ReadOnlySpan<byte> value)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, value.Length);
        hash.AppendData(length);
        hash.AppendData(value);
    }

    private static MLKemPublicKeyParameters? TryReadKemPublicKey(string? publicKey)
    {
        if (string.IsNullOrWhiteSpace(publicKey) || publicKey.Length > 2048)
        {
            return null;
        }

        try
        {
            var bytes = Convert.FromBase64String(publicKey);
            return bytes.Length == KemPublicKeyLength
                ? MLKemPublicKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, bytes)
                : null;
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            return null;
        }
    }

    private static MLKemPrivateKeyParameters? TryReadKemPrivateKey(string? privateKey)
    {
        if (string.IsNullOrWhiteSpace(privateKey) || privateKey.Length > 256)
        {
            return null;
        }

        try
        {
            var seed = Convert.FromBase64String(privateKey);
            return seed.Length == KemSeedLength
                ? MLKemPrivateKeyParameters.FromSeed(MLKemParameters.ml_kem_768, seed)
                : null;
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            return null;
        }
    }

    private static void Zero(byte[]? value)
    {
        if (value is not null)
        {
            CryptographicOperations.ZeroMemory(value);
        }
    }
}

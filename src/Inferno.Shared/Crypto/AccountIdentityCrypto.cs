using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Inferno.Shared.Crypto;

/// <summary>
/// The identity of an account: an ECDSA P-256 key and an ML-DSA-65 key
/// (FIPS 204) that sign together. Every statement of the identity carries
/// both signatures, and both have to hold: breaking P-256 (with a quantum
/// computer) or finding a flaw in ML-DSA alone forges nothing.
/// <para>
/// The identity certifies each device of the account and signs the member
/// lists of the owner's private rooms. Contacts pin it instead of every
/// single device, so a device the owner certified is accepted without
/// asking, and a device the server adds on its own is not. Its private key
/// stays on the owner's devices; a new device receives it from one of them,
/// sealed for that device.
/// </para>
/// Encodings (Base64): public key = ECDSA SubjectPublicKeyInfo (91 bytes) ·
/// ML-DSA-65 public key (1952); private key = ML-DSA-65 seed (32) · ECDSA
/// PKCS#8; signature = ECDSA r‖s (64) · ML-DSA-65 signature (3309).
/// </summary>
public static class AccountIdentityCrypto
{
    /// <summary>Longest accepted transfer envelope (the key bundle sealed for a device).</summary>
    public const int MaxTransferEnvelopeLength = 32 * 1024;

    /// <summary>Length of an identity public key as Base64.</summary>
    public const int PublicKeyLength = (EcdsaPublicKeyLength + MlDsaPublicKeyLength + 2) / 3 * 4;

    /// <summary>Length of an identity signature as Base64.</summary>
    public const int SignatureLength = (EcdsaSignatureLength + MlDsaSignatureLength + 2) / 3 * 4;

    /// <summary>Longest identity private key.</summary>
    private const int MaxPrivateKeyLength = 512;

    private const int EcdsaPublicKeyLength = 91;
    private const int EcdsaSignatureLength = 64;
    private const int MlDsaPublicKeyLength = 1952;
    private const int MlDsaSignatureLength = 3309;
    private const int MlDsaSeedLength = 32;

    private const string TransferPurpose = "account-identity";
    private const string CertificatePurpose = "device-certificate";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static E2eeKeyPair Generate()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var generator = new MLDsaKeyPairGenerator();
        generator.Init(new MLDsaKeyGenerationParameters(new SecureRandom(), MLDsaParameters.ml_dsa_65));
        var pair = generator.GenerateKeyPair();
        var seed = ((MLDsaPrivateKeyParameters)pair.Private).GetSeed();
        var pkcs8 = ecdsa.ExportPkcs8PrivateKey();
        var privateKey = new byte[seed.Length + pkcs8.Length];
        try
        {
            seed.CopyTo(privateKey, 0);
            pkcs8.CopyTo(privateKey, seed.Length);
            return new E2eeKeyPair(
                Convert.ToBase64String(privateKey),
                Convert.ToBase64String([.. ecdsa.ExportSubjectPublicKeyInfo(), .. ((MLDsaPublicKeyParameters)pair.Public).GetEncoded()]));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
            CryptographicOperations.ZeroMemory(pkcs8);
            CryptographicOperations.ZeroMemory(privateKey);
        }
    }

    public static bool IsValidPublicKey(string? publicKey) => TryReadPublicKey(publicKey, out _, out _);

    /// <summary>Lower-case hex SHA-256 of the public key (both parts).</summary>
    public static string Fingerprint(string publicKey) =>
        Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(publicKey)));

    /// <summary>The public key that belongs to <paramref name="privateKey"/>, or null if it is none.</summary>
    public static string? PublicKeyOf(string? privateKey)
    {
        if (!TryReadPrivateKey(privateKey, out var ecdsa, out var mlDsa))
        {
            return null;
        }

        using (ecdsa)
        {
            return Convert.ToBase64String([.. ecdsa.ExportSubjectPublicKeyInfo(), .. mlDsa.GetPublicKey().GetEncoded()]);
        }
    }

    /// <summary>Signs <paramref name="statement"/> for <paramref name="purpose"/> with both keys.</summary>
    public static string Sign(string privateKey, string purpose, ReadOnlySpan<byte> statement)
    {
        if (!TryReadPrivateKey(privateKey, out var ecdsa, out var mlDsa))
        {
            throw new E2eeException("The account identity key is invalid.", E2eeErrorCodes.Internal);
        }

        var message = Message(purpose, statement);
        using (ecdsa)
        {
            var classical = ecdsa.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: false);
            signer.Init(true, new ParametersWithRandom(mlDsa, new SecureRandom()));
            signer.BlockUpdate(message, 0, message.Length);
            return Convert.ToBase64String([.. classical, .. signer.GenerateSignature()]);
        }
    }

    /// <summary>True when both keys of the identity signed <paramref name="statement"/> for <paramref name="purpose"/>.</summary>
    public static bool Verify(string? publicKey, string? signature, string purpose, ReadOnlySpan<byte> statement)
    {
        if (signature is not { Length: SignatureLength } ||
            !TryReadPublicKey(publicKey, out var ecdsa, out var mlDsa))
        {
            return false;
        }

        using (ecdsa)
        {
            try
            {
                var bytes = Convert.FromBase64String(signature);
                if (bytes.Length != EcdsaSignatureLength + MlDsaSignatureLength)
                {
                    return false;
                }

                var message = Message(purpose, statement);
                if (!ecdsa.VerifyData(
                        message,
                        bytes.AsSpan(0, EcdsaSignatureLength),
                        HashAlgorithmName.SHA256,
                        DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                {
                    return false;
                }

                var verifier = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: false);
                verifier.Init(false, mlDsa);
                verifier.BlockUpdate(message, 0, message.Length);
                return verifier.VerifySignature(bytes[EcdsaSignatureLength..]);
            }
            catch (Exception exception) when (exception is FormatException or CryptographicException or ArgumentException or PlatformNotSupportedException)
            {
                return false;
            }
        }
    }

    /// <summary>The identity's certificate for one device: it covers all of the device's public keys.</summary>
    public static string CertifyDevice(
        string identityPrivateKey,
        Guid userId,
        Guid deviceId,
        string publicKey,
        string signingPublicKey,
        string kemPublicKey) =>
        Sign(identityPrivateKey, CertificatePurpose, DeviceStatement(userId, deviceId, publicKey, signingPublicKey, kemPublicKey));

    /// <summary>True when <paramref name="signature"/> certifies the device with all its keys for the account's identity.</summary>
    public static bool IsCertified(
        string? identityPublicKey,
        string? signature,
        Guid userId,
        Guid deviceId,
        string publicKey,
        string signingPublicKey,
        string kemPublicKey) =>
        Verify(identityPublicKey, signature, CertificatePurpose, DeviceStatement(userId, deviceId, publicKey, signingPublicKey, kemPublicKey));

    /// <summary>
    /// The account's key bundle (<see cref="AccountKeyBundle"/>) sealed for
    /// one device of the same account (<see cref="HybridKem"/>), signed by
    /// the device that hands it over. Only that device can open it, and only
    /// trusting the sending device's signing key.
    /// </summary>
    /// <exception cref="E2eeException">The device's keys are not usable.</exception>
    public static string WrapForDevice(
        AccountKeyBundle bundle,
        Guid userId,
        Guid fromDeviceId,
        string fromSigningPrivateKey,
        Guid toDeviceId,
        HybridRecipient to)
    {
        var plaintext = AccountVaultCrypto.SerializeBundle(bundle);
        byte[] box;
        try
        {
            box = HybridKem.Seal(plaintext, to, TransferPurpose, TransferContext(userId, fromDeviceId, toDeviceId));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        var envelope = new TransferEnvelope(userId, fromDeviceId, toDeviceId, Convert.ToBase64String(box));
        using var signer = ECDsa.Create();
        signer.ImportPkcs8PrivateKey(Convert.FromBase64String(fromSigningPrivateKey), out _);
        var signature = signer.SignData(JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions), HashAlgorithmName.SHA256);
        return JsonSerializer.Serialize(envelope with { Signature = Convert.ToBase64String(signature) }, JsonOptions);
    }

    /// <summary>The key bundle from a transfer envelope, or null.</summary>
    public static AccountKeyBundle? TryUnwrapForDevice(
        string? envelopeJson,
        Guid userId,
        Guid fromDeviceId,
        string? fromSigningPublicKey,
        Guid toDeviceId,
        HybridKeys keys)
    {
        if (string.IsNullOrWhiteSpace(envelopeJson) ||
            envelopeJson.Length > MaxTransferEnvelopeLength ||
            string.IsNullOrWhiteSpace(fromSigningPublicKey))
        {
            return null;
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<TransferEnvelope>(envelopeJson, JsonOptions);
            if (envelope is null ||
                envelope.UserId != userId ||
                envelope.FromDeviceId != fromDeviceId ||
                envelope.ToDeviceId != toDeviceId ||
                string.IsNullOrWhiteSpace(envelope.Box) ||
                string.IsNullOrWhiteSpace(envelope.Signature))
            {
                return null;
            }

            using (var verifier = ECDsa.Create())
            {
                verifier.ImportSubjectPublicKeyInfo(Convert.FromBase64String(fromSigningPublicKey), out _);
                if (!verifier.VerifyData(
                        JsonSerializer.SerializeToUtf8Bytes(envelope with { Signature = null }, JsonOptions),
                        Convert.FromBase64String(envelope.Signature),
                        HashAlgorithmName.SHA256))
                {
                    return null;
                }
            }

            var plaintext = HybridKem.TryOpen(
                Convert.FromBase64String(envelope.Box),
                keys,
                TransferPurpose,
                TransferContext(userId, fromDeviceId, toDeviceId),
                AccountVaultCrypto.MaxBundleLength);
            if (plaintext is null)
            {
                return null;
            }

            try
            {
                return AccountVaultCrypto.DeserializeBundle(plaintext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or JsonException or ArgumentException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    private static byte[] DeviceStatement(Guid userId, Guid deviceId, string publicKey, string signingPublicKey, string kemPublicKey) =>
        Encoding.UTF8.GetBytes($"{userId:N}\n{deviceId:N}\n{publicKey}\n{signingPublicKey}\n{kemPublicKey}");

    /// <summary>What both keys sign: a label, the purpose and the statement, each with its length.</summary>
    private static byte[] Message(string purpose, ReadOnlySpan<byte> statement)
    {
        if (string.IsNullOrWhiteSpace(purpose))
        {
            throw new ArgumentException("A signature needs a purpose.", nameof(purpose));
        }

        var label = "inferno-account-identity\n"u8;
        var purposeBytes = Encoding.UTF8.GetBytes(purpose);
        var message = new byte[label.Length + 4 + purposeBytes.Length + 4 + statement.Length];
        var span = message.AsSpan();
        label.CopyTo(span);
        span = span[label.Length..];
        BinaryPrimitives.WriteInt32BigEndian(span, purposeBytes.Length);
        purposeBytes.CopyTo(span[4..]);
        span = span[(4 + purposeBytes.Length)..];
        BinaryPrimitives.WriteInt32BigEndian(span, statement.Length);
        statement.CopyTo(span[4..]);
        return message;
    }

    private static bool TryReadPublicKey(
        string? publicKey,
        [NotNullWhen(true)] out ECDsa? ecdsa,
        [NotNullWhen(true)] out MLDsaPublicKeyParameters? mlDsa)
    {
        ecdsa = null;
        mlDsa = null;
        if (publicKey is not { Length: PublicKeyLength })
        {
            return false;
        }

        try
        {
            var bytes = Convert.FromBase64String(publicKey);
            if (bytes.Length != EcdsaPublicKeyLength + MlDsaPublicKeyLength ||
                !E2eeCrypto.IsP256SigningPublicKey(bytes[..EcdsaPublicKeyLength]))
            {
                return false;
            }

            var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(bytes.AsSpan(0, EcdsaPublicKeyLength), out _);
            mlDsa = MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, bytes[EcdsaPublicKeyLength..]);
            ecdsa = key;
            return true;
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException or ArgumentException or PlatformNotSupportedException)
        {
            ecdsa?.Dispose();
            ecdsa = null;
            mlDsa = null;
            return false;
        }
    }

    private static bool TryReadPrivateKey(
        string? privateKey,
        [NotNullWhen(true)] out ECDsa? ecdsa,
        [NotNullWhen(true)] out MLDsaPrivateKeyParameters? mlDsa)
    {
        ecdsa = null;
        mlDsa = null;
        if (string.IsNullOrWhiteSpace(privateKey) || privateKey.Length > MaxPrivateKeyLength * 2)
        {
            return false;
        }

        byte[]? bytes = null;
        try
        {
            bytes = Convert.FromBase64String(privateKey);
            if (bytes.Length <= MlDsaSeedLength || bytes.Length > MaxPrivateKeyLength)
            {
                return false;
            }

            var key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(bytes.AsSpan(MlDsaSeedLength), out var read);
            if (read != bytes.Length - MlDsaSeedLength ||
                !E2eeCrypto.IsP256SigningPublicKey(key.ExportSubjectPublicKeyInfo()))
            {
                key.Dispose();
                return false;
            }

            mlDsa = MLDsaPrivateKeyParameters.FromSeed(MLDsaParameters.ml_dsa_65, bytes[..MlDsaSeedLength]);
            ecdsa = key;
            return true;
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException or ArgumentException or PlatformNotSupportedException)
        {
            ecdsa?.Dispose();
            ecdsa = null;
            mlDsa = null;
            return false;
        }
        finally
        {
            if (bytes is not null)
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
    }

    private static byte[] TransferContext(Guid userId, Guid fromDeviceId, Guid toDeviceId) =>
        Encoding.UTF8.GetBytes($"{userId:N}:{fromDeviceId:N}:{toDeviceId:N}");

    private sealed record TransferEnvelope(
        Guid UserId,
        Guid FromDeviceId,
        Guid ToDeviceId,
        string Box,
        string? Signature = null);
}

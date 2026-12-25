using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Inferno.Shared.Crypto;

public sealed record E2eeKeyPair(string PrivateKey, string PublicKey);

/// <param name="code">
/// One of <see cref="E2eeErrorCodes"/> for failures of the shared crypto
/// code, so that a client can show them in the user's language; null for
/// messages a client wrote itself.
/// </param>
public sealed class E2eeException(string message, string? code = null) : Exception(message)
{
    public string? Code { get; } = code;
}

public static class E2eeErrorCodes
{
    public const string PayloadTooLong = "payload_too_long";
    public const string NoUsableRecipient = "no_usable_recipient";
    public const string EnvelopeTooLarge = "envelope_too_large";
    public const string MemberListTooLong = "member_list_too_long";

    /// <summary>Invalid keys or parameters: nothing the user can act on.</summary>
    public const string Internal = "internal";
}

/// <summary>
/// Device keys and the checks every part of the end-to-end encryption
/// shares. Messages themselves are sealed under sender keys
/// (<see cref="E2eeV2Crypto"/>); there is no other message format.
/// </summary>
public static class E2eeCrypto
{
    /// <summary>
    /// The sending device an envelope names (unauthenticated: it only says
    /// which key to verify with). Reads no further than that property.
    /// </summary>
    public static bool TryGetSenderDeviceId(string? envelopeJson, out Guid deviceId)
    {
        deviceId = Guid.Empty;
        if (string.IsNullOrEmpty(envelopeJson))
        {
            return false;
        }

        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(envelopeJson));
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isSender = reader.ValueTextEquals("senderDeviceId"u8);
                if (!reader.Read())
                {
                    return false;
                }

                if (isSender)
                {
                    return reader.TokenType == JsonTokenType.String && reader.TryGetGuid(out deviceId);
                }

                reader.Skip();
            }
        }
        catch (JsonException)
        {
        }

        return false;
    }

    public const int MaxPlaintextLength = 2000;

    /// <summary>
    /// Upper bound for the serialised payload: the message text of up to
    /// <see cref="MaxPlaintextLength"/> characters plus the binding fields
    /// and the keys of its attachments.
    /// </summary>
    public const int MaxPayloadLength = 8 * 1024;
    public const int MaxEnvelopeLength = 16 * 1024;

    public static E2eeKeyPair GenerateKeyPair()
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return new E2eeKeyPair(
            Convert.ToBase64String(key.ExportPkcs8PrivateKey()),
            Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
    }

    public static E2eeKeyPair GenerateSigningKeyPair()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new E2eeKeyPair(
            Convert.ToBase64String(key.ExportPkcs8PrivateKey()),
            Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
    }

    /// <summary>DER length of a P-256 SubjectPublicKeyInfo (uncompressed point).</summary>
    private const int P256SubjectPublicKeyInfoLength = 91;

    private const string P256Oid = "1.2.840.10045.3.1.7";

    public static bool IsValidSigningPublicKey(string? publicKey) =>
        TryDecodeP256PublicKey(publicKey, out var der) && IsP256(ECDsa.Create(), der);

    /// <summary>
    /// Only named-curve P-256 keys are accepted. Any key the platform could
    /// parse used to pass (P-384, secp256k1, explicit parameters); encrypting
    /// to such a key then threw, so one bad device broke messages and voice
    /// for everybody it was a recipient of.
    /// </summary>
    public static bool IsValidPublicKey(string? publicKey) =>
        TryDecodeP256PublicKey(publicKey, out var der) && IsP256(ECDiffieHellman.Create(), der);

    /// <summary>Whether <paramref name="der"/> is a P-256 ECDSA key as SubjectPublicKeyInfo.</summary>
    internal static bool IsP256SigningPublicKey(byte[] der) =>
        der.Length == P256SubjectPublicKeyInfoLength && IsP256(ECDsa.Create(), der);

    /// <summary>Whether <paramref name="der"/> is a P-256 ECDH key as SubjectPublicKeyInfo.</summary>
    internal static bool IsP256EcdhPublicKey(byte[] der) =>
        der.Length == P256SubjectPublicKeyInfoLength && IsP256(ECDiffieHellman.Create(), der);

    private static bool TryDecodeP256PublicKey(string? publicKey, out byte[] der)
    {
        der = [];
        if (string.IsNullOrWhiteSpace(publicKey) || publicKey.Length > 512)
        {
            return false;
        }

        try
        {
            der = Convert.FromBase64String(publicKey);
            return der.Length == P256SubjectPublicKeyInfoLength;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool IsP256(ECAlgorithm algorithm, byte[] der)
    {
        using (algorithm)
        {
            try
            {
                algorithm.ImportSubjectPublicKeyInfo(der, out var read);
                if (read != der.Length)
                {
                    return false;
                }

                var curve = algorithm.ExportParameters(false).Curve;
                return curve.IsNamed &&
                       (curve.Oid.Value == P256Oid ||
                        curve.Oid.FriendlyName is "nistP256" or "ECDSA_P256" or "ECDH_P256" or "prime256v1" or "secp256r1");
            }
            // Windows (CNG) reports a point that is not on the curve as
            // PlatformNotSupportedException, not as a CryptographicException.
            catch (Exception exception) when (exception is CryptographicException or PlatformNotSupportedException or ArgumentException)
            {
                return false;
            }
        }
    }

    public static string GetFingerprint(string publicKey)
    {
        var bytes = Convert.FromBase64String(publicKey);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}

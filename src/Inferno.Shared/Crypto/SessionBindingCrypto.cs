using System.Security.Cryptography;
using System.Text;

namespace Inferno.Shared.Crypto;

/// <summary>
/// A device's proof that a session runs on it: the device's signing key
/// signs the account, the device and the session. The keys of a device are
/// public, so binding by device ID alone let any sign-in with the password
/// slip in under one of the owner's devices in the device list and pass for
/// it there.
/// </summary>
public static class SessionBindingCrypto
{
    private const string Purpose = "inferno-session-binding-v1";

    /// <summary>Base64 is about 88 characters for a P-256 signature; anything far longer is no proof.</summary>
    private const int MaxProofLength = 256;

    public static string Sign(string signingPrivateKey, Guid userId, Guid deviceId, Guid sessionId)
    {
        using var signer = ECDsa.Create();
        signer.ImportPkcs8PrivateKey(Convert.FromBase64String(signingPrivateKey), out _);
        return Convert.ToBase64String(signer.SignData(Statement(userId, deviceId, sessionId), HashAlgorithmName.SHA256));
    }

    public static bool Verify(string? signingPublicKey, string? proof, Guid userId, Guid deviceId, Guid sessionId)
    {
        if (string.IsNullOrWhiteSpace(proof) ||
            proof.Length > MaxProofLength ||
            !E2eeCrypto.IsValidSigningPublicKey(signingPublicKey))
        {
            return false;
        }

        try
        {
            using var verifier = ECDsa.Create();
            verifier.ImportSubjectPublicKeyInfo(Convert.FromBase64String(signingPublicKey!), out _);
            return verifier.VerifyData(Statement(userId, deviceId, sessionId), Convert.FromBase64String(proof), HashAlgorithmName.SHA256);
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException)
        {
            return false;
        }
    }

    private static byte[] Statement(Guid userId, Guid deviceId, Guid sessionId) =>
        Encoding.UTF8.GetBytes($"{Purpose}\n{userId:D}\n{deviceId:D}\n{sessionId:D}");
}

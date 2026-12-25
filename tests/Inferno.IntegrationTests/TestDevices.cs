using System.Collections.Concurrent;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.IntegrationTests;

/// <summary>Device registrations as an app sends them.</summary>
internal static class TestDevices
{
    private static readonly ConcurrentDictionary<Guid, E2eeKeyPair> KemKeys = new();
    private static readonly ConcurrentDictionary<Guid, E2eeKeyPair> Identities = new();

    /// <summary>The identity of a test account, created on first use; every device of the account is certified with it.</summary>
    public static E2eeKeyPair IdentityOf(Guid userId) =>
        Identities.GetOrAdd(userId, _ => AccountIdentityCrypto.Generate());

    /// <summary>The KEM key of a device: the same every time, as a real device keeps it.</summary>
    public static E2eeKeyPair KemOf(Guid deviceId) =>
        KemKeys.GetOrAdd(deviceId, _ => HybridKem.GenerateKemKeyPair());

    /// <summary>
    /// Certified by the account's identity, which comes along as from the
    /// account's first device. <paramref name="identitySignature"/> replaces
    /// the certificate; <paramref name="certified"/> false registers a device
    /// that waits for another device of the account to confirm it.
    /// </summary>
    /// <param name="sessionId">The session that sends the request; the device signs it (see <see cref="SessionBindingCrypto"/>).</param>
    public static RegisterDeviceKeyRequest Request(
        Guid userId,
        Guid sessionId,
        Guid deviceId,
        string name,
        string publicKey,
        E2eeKeyPair signing,
        string? identitySignature = null,
        bool certified = true)
    {
        var kem = KemOf(deviceId);
        var identity = IdentityOf(userId);
        return new RegisterDeviceKeyRequest(
            deviceId,
            name,
            publicKey,
            signing.PublicKey,
            kem.PublicKey,
            certified ? identity.PublicKey : null,
            certified
                ? identitySignature ?? Certificate(userId, deviceId, publicKey, signing.PublicKey)
                : null,
            SessionBindingCrypto.Sign(signing.PrivateKey, userId, deviceId, sessionId));
    }

    /// <summary>The account identity's certificate for a device.</summary>
    public static string Certificate(Guid userId, Guid deviceId, string publicKey, string signingPublicKey) =>
        AccountIdentityCrypto.CertifyDevice(IdentityOf(userId).PrivateKey, userId, deviceId, publicKey, signingPublicKey, KemOf(deviceId).PublicKey);
}

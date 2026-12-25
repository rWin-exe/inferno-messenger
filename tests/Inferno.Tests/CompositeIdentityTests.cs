using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class CompositeIdentityTests
{
    private static readonly byte[] Statement = "statement"u8.ToArray();

    [Fact]
    public void An_Identity_Signs_With_Both_Keys_And_Both_Have_To_Hold()
    {
        var identity = AccountIdentityCrypto.Generate();
        var signature = AccountIdentityCrypto.Sign(identity.PrivateKey, "test", Statement);

        Assert.Equal(AccountIdentityCrypto.PublicKeyLength, identity.PublicKey.Length);
        Assert.Equal(AccountIdentityCrypto.SignatureLength, signature.Length);
        Assert.True(AccountIdentityCrypto.IsValidPublicKey(identity.PublicKey));
        Assert.Equal(identity.PublicKey, AccountIdentityCrypto.PublicKeyOf(identity.PrivateKey));
        Assert.True(AccountIdentityCrypto.Verify(identity.PublicKey, signature, "test", Statement));

        // Another purpose, statement or identity.
        Assert.False(AccountIdentityCrypto.Verify(identity.PublicKey, signature, "other", Statement));
        Assert.False(AccountIdentityCrypto.Verify(identity.PublicKey, signature, "test", "other"u8));
        Assert.False(AccountIdentityCrypto.Verify(AccountIdentityCrypto.Generate().PublicKey, signature, "test", Statement));

        // Each half of the signature alone, the other half taken from a
        // signature of another statement.
        var other = Convert.FromBase64String(AccountIdentityCrypto.Sign(identity.PrivateKey, "test", "other"u8));
        var bytes = Convert.FromBase64String(signature);
        Assert.False(AccountIdentityCrypto.Verify(identity.PublicKey, Convert.ToBase64String([.. other[..64], .. bytes[64..]]), "test", Statement));
        Assert.False(AccountIdentityCrypto.Verify(identity.PublicKey, Convert.ToBase64String([.. bytes[..64], .. other[64..]]), "test", Statement));
    }

    [Fact]
    public void A_Public_Key_With_A_Swapped_Half_Verifies_Nothing()
    {
        var identity = AccountIdentityCrypto.Generate();
        var stranger = AccountIdentityCrypto.Generate();
        var signature = AccountIdentityCrypto.Sign(identity.PrivateKey, "test", Statement);
        var own = Convert.FromBase64String(identity.PublicKey);
        var foreign = Convert.FromBase64String(stranger.PublicKey);

        Assert.False(AccountIdentityCrypto.Verify(Convert.ToBase64String([.. own[..91], .. foreign[91..]]), signature, "test", Statement));
        Assert.False(AccountIdentityCrypto.Verify(Convert.ToBase64String([.. foreign[..91], .. own[91..]]), signature, "test", Statement));
        Assert.NotEqual(AccountIdentityCrypto.Fingerprint(identity.PublicKey), AccountIdentityCrypto.Fingerprint(Convert.ToBase64String([.. own[..91], .. foreign[91..]])));
    }

    [Fact]
    public void Malformed_Keys_And_Signatures_Are_Refused()
    {
        var identity = AccountIdentityCrypto.Generate();
        var signature = AccountIdentityCrypto.Sign(identity.PrivateKey, "test", Statement);

        Assert.False(AccountIdentityCrypto.IsValidPublicKey(null));
        Assert.False(AccountIdentityCrypto.IsValidPublicKey(E2eeCrypto.GenerateSigningKeyPair().PublicKey));
        Assert.False(AccountIdentityCrypto.IsValidPublicKey(new string('A', AccountIdentityCrypto.PublicKeyLength)));
        Assert.Null(AccountIdentityCrypto.PublicKeyOf(E2eeCrypto.GenerateSigningKeyPair().PrivateKey));
        Assert.Null(AccountIdentityCrypto.PublicKeyOf("###"));
        Assert.False(AccountIdentityCrypto.Verify(identity.PublicKey, signature[..^4], "test", Statement));
        Assert.False(AccountIdentityCrypto.Verify(identity.PublicKey, new string('A', AccountIdentityCrypto.SignatureLength), "test", Statement));
        Assert.Throws<E2eeException>(() => AccountIdentityCrypto.Sign("###", "test", Statement));
    }

    [Fact]
    public void A_Device_Certificate_Covers_All_Keys_Of_The_Device()
    {
        var identity = AccountIdentityCrypto.Generate();
        var user = Guid.NewGuid();
        var device = Guid.NewGuid();
        var ecdh = E2eeCrypto.GenerateKeyPair().PublicKey;
        var signing = E2eeCrypto.GenerateSigningKeyPair().PublicKey;
        var kem = HybridKem.GenerateKemKeyPair().PublicKey;
        var certificate = AccountIdentityCrypto.CertifyDevice(identity.PrivateKey, user, device, ecdh, signing, kem);

        Assert.True(AccountIdentityCrypto.IsCertified(identity.PublicKey, certificate, user, device, ecdh, signing, kem));
        Assert.False(AccountIdentityCrypto.IsCertified(identity.PublicKey, certificate, user, device, ecdh, signing, HybridKem.GenerateKemKeyPair().PublicKey));
        Assert.False(AccountIdentityCrypto.IsCertified(identity.PublicKey, certificate, user, device, E2eeCrypto.GenerateKeyPair().PublicKey, signing, kem));
        Assert.False(AccountIdentityCrypto.IsCertified(identity.PublicKey, certificate, user, device, ecdh, E2eeCrypto.GenerateSigningKeyPair().PublicKey, kem));
        Assert.False(AccountIdentityCrypto.IsCertified(identity.PublicKey, certificate, user, Guid.NewGuid(), ecdh, signing, kem));
        Assert.False(AccountIdentityCrypto.IsCertified(identity.PublicKey, certificate, Guid.NewGuid(), device, ecdh, signing, kem));

        // A certificate is no member list, and the other way round.
        Assert.False(AccountIdentityCrypto.Verify(identity.PublicKey, certificate, "room-members", Statement));
    }
}

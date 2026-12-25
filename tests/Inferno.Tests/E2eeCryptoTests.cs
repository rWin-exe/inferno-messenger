using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

/// <summary>The checks every part of the encryption shares. Messages are covered in <see cref="E2eeV2CryptoTests"/>.</summary>
public sealed class E2eeCryptoTests
{
    public static TheoryData<string> ForeignCurves =>
    [
        "nistP384",
        "nistP521",
        "brainpoolP256r1"
    ];

    [Theory]
    [MemberData(nameof(ForeignCurves))]
    public void Only_named_P256_keys_are_valid_device_keys(string curveName)
    {
        System.Security.Cryptography.ECDiffieHellman foreign;
        try
        {
            foreign = System.Security.Cryptography.ECDiffieHellman.Create(
                System.Security.Cryptography.ECCurve.CreateFromFriendlyName(curveName));
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return; // Curve not offered by this platform's crypto library.
        }
        catch (PlatformNotSupportedException)
        {
            return;
        }

        using (foreign)
        {
            var encoded = Convert.ToBase64String(foreign.ExportSubjectPublicKeyInfo());
            Assert.False(E2eeCrypto.IsValidPublicKey(encoded));
            Assert.False(E2eeCrypto.IsValidSigningPublicKey(encoded));
        }

        Assert.True(E2eeCrypto.IsValidPublicKey(E2eeCrypto.GenerateKeyPair().PublicKey));
        Assert.True(E2eeCrypto.IsValidSigningPublicKey(E2eeCrypto.GenerateSigningKeyPair().PublicKey));
    }

    [Fact]
    public void Anything_but_an_envelope_of_the_one_format_has_no_header()
    {
        Assert.Null(E2eeV2Crypto.TryReadHeader(null));
        Assert.Null(E2eeV2Crypto.TryReadHeader("no envelope"));
        Assert.Null(E2eeV2Crypto.TryReadHeader("{\"version\":\"2\"}"));
        Assert.Null(E2eeV2Crypto.TryReadHeader(TestEnvelopes.For(Guid.NewGuid()).Replace("\"version\":2", "\"version\":1", StringComparison.Ordinal)));
        Assert.NotNull(E2eeV2Crypto.TryReadHeader(TestEnvelopes.For(Guid.NewGuid())));
    }
}

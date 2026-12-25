using System.Text;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class HybridKemTests
{
    private const string Purpose = "test";
    private static readonly byte[] Context = "conversation|device"u8.ToArray();

    private sealed record Device(E2eeKeyPair Ecdh, E2eeKeyPair Kem)
    {
        public HybridRecipient Recipient => new(Ecdh.PublicKey, Kem.PublicKey);

        public HybridKeys Keys => new(Ecdh.PrivateKey, Kem.PrivateKey);
    }

    private static Device NewDevice() => new(E2eeCrypto.GenerateKeyPair(), HybridKem.GenerateKemKeyPair());

    [Theory]
    [InlineData(0)]
    [InlineData(32)]
    [InlineData(700)]
    public void A_box_opens_for_its_device_purpose_and_context(int length)
    {
        var device = NewDevice();
        var content = Enumerable.Range(0, length).Select(index => (byte)index).ToArray();

        var box = HybridKem.Seal(content, device.Recipient, Purpose, Context);

        Assert.Equal(HybridKem.Overhead + length, box.Length);
        Assert.Equal(HybridKem.Base64Length(length), Convert.ToBase64String(box).Length);
        Assert.Equal(content, HybridKem.TryOpen(box, device.Keys, Purpose, Context, length));
    }

    [Fact]
    public void A_box_does_not_open_for_another_device_purpose_or_context()
    {
        var device = NewDevice();
        var box = HybridKem.Seal("secret"u8, device.Recipient, Purpose, Context);

        Assert.Null(HybridKem.TryOpen(box, NewDevice().Keys, Purpose, Context, 64));
        Assert.Null(HybridKem.TryOpen(box, device.Keys, "other", Context, 64));
        Assert.Null(HybridKem.TryOpen(box, device.Keys, Purpose, "conversation|other"u8, 64));
        Assert.Null(HybridKem.TryOpen(box, device.Keys, Purpose, [], 64));
    }

    [Fact]
    public void Each_secret_alone_opens_nothing()
    {
        // With only the ECDH key (what a quantum computer would yield) or
        // only the KEM key, the box stays shut.
        var device = NewDevice();
        var box = HybridKem.Seal("secret"u8, device.Recipient, Purpose, Context);

        Assert.Null(HybridKem.TryOpen(box, device.Keys with { KemPrivateKey = HybridKem.GenerateKemKeyPair().PrivateKey }, Purpose, Context, 64));
        Assert.Null(HybridKem.TryOpen(box, device.Keys with { EcdhPrivateKey = E2eeCrypto.GenerateKeyPair().PrivateKey }, Purpose, Context, 64));
        Assert.Null(HybridKem.TryOpen(box, device.Keys with { KemPrivateKey = string.Empty }, Purpose, Context, 64));
        Assert.Null(HybridKem.TryOpen(box, device.Keys with { EcdhPrivateKey = string.Empty }, Purpose, Context, 64));
    }

    [Theory]
    [InlineData(0, 91)]        // ephemeral ECDH key
    [InlineData(91, 1088)]     // KEM ciphertext
    [InlineData(1179, 6)]      // ciphertext
    [InlineData(1185, 16)]     // tag
    public void A_box_with_a_part_from_another_box_does_not_open(int offset, int length)
    {
        var device = NewDevice();
        var box = HybridKem.Seal("secret"u8, device.Recipient, Purpose, Context);
        var other = HybridKem.Seal("secret"u8, device.Recipient, Purpose, Context);
        Array.Copy(other, offset, box, offset, length);

        Assert.Null(HybridKem.TryOpen(box, device.Keys, Purpose, Context, 64));
    }

    [Fact]
    public void A_flipped_bit_anywhere_is_noticed()
    {
        var device = NewDevice();
        var original = HybridKem.Seal("secret"u8, device.Recipient, Purpose, Context);
        foreach (var position in new[] { 30, 90, 91, 600, 1178, 1179, 1184, original.Length - 1 })
        {
            var box = (byte[])original.Clone();
            box[position] ^= 0x01;

            Assert.Null(HybridKem.TryOpen(box, device.Keys, Purpose, Context, 64));
        }
    }

    [Fact]
    public void Boxes_are_randomized_and_size_limits_hold()
    {
        var device = NewDevice();
        var first = HybridKem.Seal("secret"u8, device.Recipient, Purpose, Context);
        var second = HybridKem.Seal("secret"u8, device.Recipient, Purpose, Context);

        Assert.NotEqual(first, second);
        Assert.Null(HybridKem.TryOpen(first, device.Keys, Purpose, Context, maxContentLength: 5));
        Assert.Null(HybridKem.TryOpen(first.AsSpan(0, HybridKem.Overhead - 1), device.Keys, Purpose, Context, 64));
        Assert.Equal("secret", Encoding.UTF8.GetString(HybridKem.TryOpen(first, device.Keys, Purpose, Context, 6)!));
    }

    [Fact]
    public void Unusable_recipient_keys_are_refused_before_anything_is_sealed()
    {
        var device = NewDevice();

        var noKem = Assert.Throws<E2eeException>(() =>
            HybridKem.Seal("secret"u8, device.Recipient with { KemPublicKey = "AAAA" }, Purpose, Context));
        var noEcdh = Assert.Throws<E2eeException>(() =>
            HybridKem.Seal("secret"u8, device.Recipient with { EcdhPublicKey = E2eeCrypto.GenerateSigningKeyPair().PublicKey[..40] }, Purpose, Context));

        Assert.Equal(E2eeErrorCodes.NoUsableRecipient, noKem.Code);
        Assert.Equal(E2eeErrorCodes.NoUsableRecipient, noEcdh.Code);
    }

    [Fact]
    public void A_box_whose_ephemeral_key_is_no_p256_point_is_refused()
    {
        var device = NewDevice();
        var box = HybridKem.Seal("secret"u8, device.Recipient, Purpose, Context);
        Array.Fill(box, (byte)0x41, 30, 61);

        Assert.Null(HybridKem.TryOpen(box, device.Keys, Purpose, Context, 64));
    }
}

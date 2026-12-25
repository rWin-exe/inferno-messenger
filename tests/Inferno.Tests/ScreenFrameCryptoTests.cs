using System.Security.Cryptography;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// Screen share images sealed with a key of the call: they open only with
/// that key, for that room and sharer, and the server can check nothing but
/// their shape.
/// </summary>
public sealed class ScreenFrameCryptoTests
{
    private static readonly Guid Channel = Guid.NewGuid();
    private static readonly Guid Epoch = Guid.NewGuid();
    private static readonly Guid Sharer = Guid.NewGuid();

    [Fact]
    public void A_Frame_Opens_Only_With_Its_Key_Room_And_Sharer()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        byte[] image = [0xFF, 0xD8, 1, 2, 3, 0xFF, 0xD9];
        var frame = ScreenFrameCrypto.Seal(key, Channel, Epoch, Sharer, 42, image);

        Assert.Equal(image.Length + ScreenFrameCrypto.Overhead, frame.Length);
        Assert.Equal(image, ScreenFrameCrypto.TryOpen(frame, key, Channel, Sharer));
        Assert.Null(ScreenFrameCrypto.TryOpen(frame, RandomNumberGenerator.GetBytes(32), Channel, Sharer));
        Assert.Null(ScreenFrameCrypto.TryOpen(frame, key, Guid.NewGuid(), Sharer));
        Assert.Null(ScreenFrameCrypto.TryOpen(frame, key, Channel, Guid.NewGuid()));

        Assert.True(ScreenFrameCrypto.TryReadHeader(frame, out var epoch, out var sequence));
        Assert.Equal(Epoch, epoch);
        Assert.Equal(42, sequence);
    }

    [Fact]
    public void A_Changed_Frame_Does_Not_Open()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var frame = ScreenFrameCrypto.Seal(key, Channel, Epoch, Sharer, 7, [1, 2, 3, 4]);

        // The sequence is bound: an earlier image cannot be renumbered as a newer one.
        var renumbered = (byte[])frame.Clone();
        renumbered[1 + ScreenFrameCrypto.EpochSize + ScreenFrameCrypto.SequenceSize - 1] ^= 1;
        Assert.Null(ScreenFrameCrypto.TryOpen(renumbered, key, Channel, Sharer));

        var changed = (byte[])frame.Clone();
        changed[ScreenFrameCrypto.HeaderSize] ^= 1;
        Assert.Null(ScreenFrameCrypto.TryOpen(changed, key, Channel, Sharer));
    }

    [Fact]
    public void The_Server_Takes_Only_The_Shape_Of_A_Sealed_Frame()
    {
        var frame = ScreenFrameCrypto.Seal(RandomNumberGenerator.GetBytes(32), Channel, Epoch, Sharer, 1, [9]);

        Assert.True(ScreenFrameCrypto.IsWellFormed(frame));
        // A plain JPEG is no sealed frame.
        Assert.False(ScreenFrameCrypto.IsWellFormed([0xFF, 0xD8, 0xFF, 0xD9]));
        Assert.False(ScreenFrameCrypto.IsWellFormed(frame.AsSpan(0, ScreenFrameCrypto.Overhead)));
        var otherVersion = (byte[])frame.Clone();
        otherVersion[0] = 2;
        Assert.False(ScreenFrameCrypto.IsWellFormed(otherVersion));
    }

    [Fact]
    public void Screen_Keys_Are_Separate_From_The_Audio()
    {
        // The same epoch key seals audio and images; an image must not open
        // as an audio frame or the other way round.
        var key = RandomNumberGenerator.GetBytes(32);
        using var audioCipher = VoiceE2eeCrypto.CreateFrameCipher(key, Channel, Epoch, Sharer);
        var audio = VoiceE2eeCrypto.EncryptFrame(audioCipher, Channel, Epoch, Sharer, 5, [1, 2, 3]);
        Assert.False(ScreenFrameCrypto.IsWellFormed(audio) &&
                     ScreenFrameCrypto.TryOpen(audio, key, Channel, Sharer) is not null);
        var image = ScreenFrameCrypto.Seal(key, Channel, Epoch, Sharer, 5, [1, 2, 3]);
        var output = new byte[VoiceE2eeCrypto.MaxFrameOpusSize];
        Assert.False(VoiceE2eeCrypto.TryDecryptFrame(image, audioCipher, Channel, Epoch, Sharer, 5, output, out _));
    }
}

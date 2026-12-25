using System.Security.Cryptography;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class E2eeFileCryptoTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(2048)]
    [InlineData((2 * ChunkedAead.ChunkSize) + 17)]
    public async Task A_file_survives_the_round_trip_as_opaque_blocks(int length)
    {
        var plaintext = RandomNumberGenerator.GetBytes(length);
        var conversationId = Guid.NewGuid();
        var (ciphertext, info) = await EncryptAsync(plaintext, conversationId, "screenshot.png");

        Assert.Equal(E2eeFileCrypto.EncryptedLength(length), ciphertext.Length);
        Assert.Equal(E2eeFileCrypto.FormatVersion, ciphertext[0]);
        Assert.Equal((length, Convert.ToHexStringLower(SHA256.HashData(plaintext))), (info.Size, info.Sha256));
        Assert.Equal(plaintext, await DecryptAsync(ciphertext, conversationId, "screenshot.png", info));
    }

    [Fact]
    public async Task Another_conversation_or_name_cannot_open_it()
    {
        var plaintext = RandomNumberGenerator.GetBytes(64);
        var conversationId = Guid.NewGuid();
        var (ciphertext, info) = await EncryptAsync(plaintext, conversationId, "a.txt");

        Assert.Null(await DecryptAsync(ciphertext, Guid.NewGuid(), "a.txt", info));
        Assert.Null(await DecryptAsync(ciphertext, conversationId, "b.txt", info));
    }

    [Fact]
    public async Task A_changed_or_shortened_file_or_a_wrong_promise_is_refused()
    {
        var plaintext = RandomNumberGenerator.GetBytes(ChunkedAead.ChunkSize + 128);
        var conversationId = Guid.NewGuid();
        var (ciphertext, info) = await EncryptAsync(plaintext, conversationId, "a.bin");

        var flipped = (byte[])ciphertext.Clone();
        flipped[10] ^= 0x01;
        Assert.Null(await DecryptAsync(flipped, conversationId, "a.bin", info));
        Assert.Null(await DecryptAsync(ciphertext[..^1], conversationId, "a.bin", info));
        Assert.Null(await DecryptAsync([0x01, .. ciphertext[1..]], conversationId, "a.bin", info));

        // The signed size and hash have to match what opened.
        Assert.Null(await DecryptAsync(ciphertext, conversationId, "a.bin", info with { Size = info.Size + 1 }));
        Assert.Null(await DecryptAsync(ciphertext, conversationId, "a.bin", info with { Sha256 = new string('0', 64) }));
        Assert.Null(await DecryptAsync(ciphertext, conversationId, "a.bin", info with { Key = "kein-schlüssel" }));
    }

    private static async Task<(byte[] Ciphertext, E2eeFileInfo Info)> EncryptAsync(byte[] plaintext, Guid conversationId, string fileName)
    {
        var ciphertext = new MemoryStream();
        var info = await E2eeFileCrypto.EncryptAsync(new MemoryStream(plaintext), ciphertext, conversationId, fileName);
        return (ciphertext.ToArray(), info);
    }

    private static async Task<byte[]?> DecryptAsync(byte[] ciphertext, Guid conversationId, string fileName, E2eeFileInfo info)
    {
        var plaintext = new MemoryStream();
        return await E2eeFileCrypto.DecryptAsync(new MemoryStream(ciphertext), plaintext, conversationId, fileName, info)
            ? plaintext.ToArray()
            : null;
    }
}

using System.Security.Cryptography;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class ChunkedAeadTests
{
    private static readonly byte[] Aad = "inferno-test|stream"u8.ToArray();

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(ChunkedAead.ChunkSize - 1)]
    [InlineData(ChunkedAead.ChunkSize)]
    [InlineData(ChunkedAead.ChunkSize + 1)]
    [InlineData((3 * ChunkedAead.ChunkSize) + 12345)]
    public async Task A_stream_survives_the_round_trip_with_the_length_it_promises(int length)
    {
        var key = RandomNumberGenerator.GetBytes(ChunkedAead.KeySize);
        var plaintext = RandomNumberGenerator.GetBytes(length);

        var sealedBytes = await EncryptAsync(plaintext, key);

        Assert.Equal(ChunkedAead.EncryptedLength(length), sealedBytes.Length);
        Assert.Equal(plaintext, await DecryptAsync(sealedBytes, key));
    }

    [Fact]
    public async Task Every_changed_moved_or_missing_block_is_noticed()
    {
        var key = RandomNumberGenerator.GetBytes(ChunkedAead.KeySize);
        var plaintext = RandomNumberGenerator.GetBytes((3 * ChunkedAead.ChunkSize) + 100);
        var sealedBytes = await EncryptAsync(plaintext, key);
        const int block = ChunkedAead.ChunkSize + ChunkedAead.TagSize;

        // A flipped bit in any block, in its text or its tag.
        foreach (var offset in new[] { 0, block - 1, block + 7, (3 * block) + 3, sealedBytes.Length - 1 })
        {
            var flipped = (byte[])sealedBytes.Clone();
            flipped[offset] ^= 0x01;
            await AssertRefusedAsync(flipped, key);
        }

        // Two blocks swapped.
        var swapped = (byte[])sealedBytes.Clone();
        sealedBytes.AsSpan(0, block).CopyTo(swapped.AsSpan(block, block));
        sealedBytes.AsSpan(block, block).CopyTo(swapped.AsSpan(0, block));
        await AssertRefusedAsync(swapped, key);

        // Cut off after a whole block: the block before the cut is not the last one.
        await AssertRefusedAsync(sealedBytes[..(3 * block)], key);
        await AssertRefusedAsync(sealedBytes[..block], key);

        // Cut off inside a block, or a block too many.
        await AssertRefusedAsync(sealedBytes[..^5], key);
        await AssertRefusedAsync([.. sealedBytes, .. sealedBytes[..block]], key);

        // A block left out in the middle.
        await AssertRefusedAsync([.. sealedBytes[..block], .. sealedBytes[(2 * block)..]], key);
    }

    [Fact]
    public async Task Another_key_or_other_associated_data_does_not_open_it()
    {
        var key = RandomNumberGenerator.GetBytes(ChunkedAead.KeySize);
        var sealedBytes = await EncryptAsync(RandomNumberGenerator.GetBytes(1000), key);

        await AssertRefusedAsync(sealedBytes, RandomNumberGenerator.GetBytes(ChunkedAead.KeySize));
        await Assert.ThrowsAnyAsync<CryptographicException>(() =>
            ChunkedAead.DecryptAsync(new MemoryStream(sealedBytes), Stream.Null, key, "inferno-test|other"u8.ToArray()));
    }

    [Fact]
    public async Task An_empty_or_too_short_input_is_no_stream()
    {
        var key = RandomNumberGenerator.GetBytes(ChunkedAead.KeySize);

        await AssertRefusedAsync([], key);
        await AssertRefusedAsync(new byte[ChunkedAead.TagSize - 1], key);
    }

    [Fact]
    public async Task A_reader_checks_the_first_block_before_handing_anything_out()
    {
        var key = RandomNumberGenerator.GetBytes(ChunkedAead.KeySize);
        var plaintext = RandomNumberGenerator.GetBytes(ChunkedAead.ChunkSize + 10);
        var sealedBytes = await EncryptAsync(plaintext, key);

        using (var wrong = new ChunkedAead.Reader(new MemoryStream(sealedBytes), RandomNumberGenerator.GetBytes(32), Aad))
        {
            await Assert.ThrowsAnyAsync<CryptographicException>(() => wrong.ReadBlockAsync());
        }

        using var right = new ChunkedAead.Reader(new MemoryStream(sealedBytes), key, Aad);
        var first = (await right.ReadBlockAsync()).ToArray();
        var second = (await right.ReadBlockAsync()).ToArray();
        Assert.Equal(plaintext, first.Concat(second).ToArray());
        Assert.True((await right.ReadBlockAsync()).IsEmpty);
    }

    [Fact]
    public async Task The_hash_sees_every_plaintext_byte_on_both_sides()
    {
        var key = RandomNumberGenerator.GetBytes(ChunkedAead.KeySize);
        var plaintext = RandomNumberGenerator.GetBytes((2 * ChunkedAead.ChunkSize) + 5);
        using var sending = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var receiving = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var sealedStream = new MemoryStream();

        await ChunkedAead.EncryptAsync(new MemoryStream(plaintext), sealedStream, key, Aad, sending);
        await ChunkedAead.DecryptAsync(new MemoryStream(sealedStream.ToArray()), Stream.Null, key, Aad, receiving);

        var expected = SHA256.HashData(plaintext);
        Assert.Equal(expected, sending.GetHashAndReset());
        Assert.Equal(expected, receiving.GetHashAndReset());
    }

    private static async Task<byte[]> EncryptAsync(byte[] plaintext, byte[] key)
    {
        var sealedStream = new MemoryStream();
        await ChunkedAead.EncryptAsync(new MemoryStream(plaintext), sealedStream, key, Aad);
        return sealedStream.ToArray();
    }

    private static async Task<byte[]> DecryptAsync(byte[] sealedBytes, byte[] key)
    {
        var plaintext = new MemoryStream();
        await ChunkedAead.DecryptAsync(new MemoryStream(sealedBytes), plaintext, key, Aad);
        return plaintext.ToArray();
    }

    private static Task AssertRefusedAsync(byte[] sealedBytes, byte[] key) =>
        Assert.ThrowsAnyAsync<CryptographicException>(() => DecryptAsync(sealedBytes, key));
}

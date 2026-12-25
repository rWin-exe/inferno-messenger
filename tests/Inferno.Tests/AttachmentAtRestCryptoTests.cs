using System.Security.Cryptography;
using Inferno.Server.Services;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// The format attachments are stored in on the server's disk: magic and salt,
/// then the file in blocks under a key of its own, read and written as
/// streams.
/// </summary>
public sealed class AttachmentAtRestCryptoTests
{
    private const int Block = ChunkedAead.ChunkSize + ChunkedAead.TagSize;

    [Theory]
    [InlineData(1)]
    [InlineData(ChunkedAead.ChunkSize)]
    [InlineData(ChunkedAead.ChunkSize + 1)]
    [InlineData((3 * ChunkedAead.ChunkSize) + 12345)]
    public async Task A_file_survives_the_round_trip_with_its_length_and_hash(int length)
    {
        var ringKey = RandomNumberGenerator.GetBytes(32);
        var file = RandomNumberGenerator.GetBytes(length);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var stored = new MemoryStream();

        var size = await AttachmentAtRestCrypto.EncryptAsync(new MemoryStream(file), stored, ringKey, hash, CancellationToken.None);

        Assert.Equal(length, size);
        Assert.Equal(SHA256.HashData(file), hash.GetHashAndReset());
        Assert.Equal(AttachmentAtRestCrypto.HeaderLength + ChunkedAead.EncryptedLength(length), stored.Length);
        Assert.Equal("INFATT02"u8.ToArray(), stored.ToArray()[..8]);
        Assert.Equal(file, await DecryptAsync(stored.ToArray(), [ringKey]));
    }

    [Fact]
    public async Task Every_file_gets_a_key_of_its_own()
    {
        // The blocks' nonces are only their numbers, so two files must never
        // share a key: the same content under the same ring key comes out
        // with another salt and other blocks altogether.
        var ringKey = RandomNumberGenerator.GetBytes(32);
        var file = new byte[ChunkedAead.ChunkSize + 10];
        var first = await EncryptAsync(file, ringKey);
        var second = await EncryptAsync(file, ringKey);
        var header = AttachmentAtRestCrypto.HeaderLength;

        Assert.NotEqual(first[8..header], second[8..header]);
        Assert.NotEqual(first[header..(header + Block)], second[header..(header + Block)]);

        // A block of one file does not open in the other.
        byte[] spliced = [.. first[..(header + Block)], .. second[(header + Block)..]];
        await AssertRefusedAsync(spliced, ringKey);
    }

    [Fact]
    public async Task Each_key_of_the_ring_is_tried_and_no_other_key_opens_the_file()
    {
        var old = RandomNumberGenerator.GetBytes(32);
        var current = RandomNumberGenerator.GetBytes(32);
        var file = RandomNumberGenerator.GetBytes((2 * ChunkedAead.ChunkSize) + 7);
        var stored = await EncryptAsync(file, old);

        // As after a rotation: the newer key first, the one that fits later.
        Assert.Equal(file, await DecryptAsync(stored, [current, old]));

        await AssertRefusedAsync(stored, current);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => DecryptAsync(stored, []));
    }

    [Fact]
    public async Task A_changed_cut_or_extended_file_is_refused()
    {
        var ringKey = RandomNumberGenerator.GetBytes(32);
        var file = RandomNumberGenerator.GetBytes((3 * ChunkedAead.ChunkSize) + 100);
        var stored = await EncryptAsync(file, ringKey);
        var header = AttachmentAtRestCrypto.HeaderLength;

        // The magic, the salt (another key), and a block anywhere, in its
        // text or its tag.
        foreach (var offset in new[] { 0, 8, header - 1, header, header + Block + 5, stored.Length - 1 })
        {
            var changed = (byte[])stored.Clone();
            changed[offset] ^= 0x01;
            await AssertRefusedAsync(changed, ringKey);
        }

        // Cut off inside the header, after a whole block or inside one; a
        // block too many.
        await AssertRefusedAsync(stored[..(header - 1)], ringKey);
        await AssertRefusedAsync(stored[..(header + Block)], ringKey);
        await AssertRefusedAsync(stored[..^1], ringKey);
        await AssertRefusedAsync([.. stored, .. stored[header..(header + Block)]], ringKey);

        // No encrypted attachment at all.
        await AssertRefusedAsync(file, ringKey);
    }

    [Fact]
    public async Task A_block_damaged_after_the_first_is_refused_where_it_is_read()
    {
        var ringKey = RandomNumberGenerator.GetBytes(32);
        var file = RandomNumberGenerator.GetBytes((2 * ChunkedAead.ChunkSize) + 1);
        var stored = await EncryptAsync(file, ringKey);
        stored[AttachmentAtRestCrypto.HeaderLength + Block + 3] ^= 0x01;

        // The first block finds the key; the damage shows only when the
        // second block is read, and nothing of it is handed out.
        await using var plaintext = await AttachmentAtRestCrypto.OpenAsync(
            new MemoryStream(stored), [ringKey], CancellationToken.None);
        Assert.Equal(file[..ChunkedAead.ChunkSize], (await plaintext.ReadBlockAsync()).ToArray());
        await Assert.ThrowsAnyAsync<CryptographicException>(async () => await plaintext.ReadBlockAsync());
    }

    [Fact]
    public async Task The_plaintext_reads_in_pieces_that_do_not_follow_the_blocks()
    {
        // As the scanner and the re-encryption read it.
        var ringKey = RandomNumberGenerator.GetBytes(32);
        var file = RandomNumberGenerator.GetBytes((2 * ChunkedAead.ChunkSize) + 333);
        var stored = await EncryptAsync(file, ringKey);
        await using var plaintext = await AttachmentAtRestCrypto.OpenAsync(
            new MemoryStream(stored), [ringKey], CancellationToken.None);

        var read = new MemoryStream();
        var buffer = new byte[1000];
        int count;
        while ((count = await plaintext.ReadAsync(buffer)) > 0)
        {
            read.Write(buffer, 0, count);
        }

        Assert.Equal(file, read.ToArray());
        Assert.True((await plaintext.ReadBlockAsync()).IsEmpty);
    }

    private static async Task<byte[]> EncryptAsync(byte[] file, byte[] ringKey)
    {
        var stored = new MemoryStream();
        await AttachmentAtRestCrypto.EncryptAsync(new MemoryStream(file), stored, ringKey, null, CancellationToken.None);
        return stored.ToArray();
    }

    private static async Task<byte[]> DecryptAsync(byte[] stored, IReadOnlyList<byte[]> ringKeys)
    {
        await using var plaintext = await AttachmentAtRestCrypto.OpenAsync(
            new MemoryStream(stored), ringKeys, CancellationToken.None);
        var file = new MemoryStream();
        await plaintext.CopyToAsync(file);
        return file.ToArray();
    }

    private static Task AssertRefusedAsync(byte[] stored, byte[] ringKey) =>
        Assert.ThrowsAnyAsync<CryptographicException>(() => DecryptAsync(stored, [ringKey]));
}

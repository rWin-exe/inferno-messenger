using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Inferno.Shared.Crypto;

/// <summary>
/// Authenticated encryption of a stream in blocks of <see cref="ChunkSize"/>
/// bytes (AES-256-GCM per block), so that neither the plaintext nor the
/// ciphertext of a large file has to be in memory at once.
/// <para>
/// Each block's nonce is its number and whether it is the last one; the key
/// must be used for one stream only. A block moved, left out, repeated or
/// taken from another stream fails to open, and so does a stream cut off
/// after any block or extended by one: the last block says that it is the
/// last. What a reader hands out before it fails is not to be used.
/// </para>
/// </summary>
/// <remarks>
/// Layout: the blocks one after another, each its ciphertext and a 16-byte
/// tag; every block but the last holds exactly <see cref="ChunkSize"/>
/// bytes of plaintext. An empty stream is one block with only a tag.
/// </remarks>
public static class ChunkedAead
{
    public const int ChunkSize = 64 * 1024;
    public const int TagSize = 16;
    public const int KeySize = 32;
    private const int NonceSize = 12;

    /// <summary>Length of the encrypted form of <paramref name="plaintextLength"/> bytes.</summary>
    public static long EncryptedLength(long plaintextLength) =>
        plaintextLength + (Math.Max(1, (plaintextLength + ChunkSize - 1) / ChunkSize) * TagSize);

    /// <summary>
    /// Encrypts <paramref name="source"/> until its end into
    /// <paramref name="destination"/>. Returns the plaintext length;
    /// <paramref name="plaintextHash"/>, when given, sees every plaintext byte.
    /// </summary>
    public static async Task<long> EncryptAsync(
        Stream source,
        Stream destination,
        byte[] key,
        byte[] associatedData,
        IncrementalHash? plaintextHash = null,
        CancellationToken cancellationToken = default)
    {
        if (key.Length != KeySize)
        {
            throw new ArgumentException("The key must be 32 bytes.", nameof(key));
        }

        var current = new byte[ChunkSize];
        var next = new byte[ChunkSize];
        var sealedBlock = new byte[ChunkSize + TagSize];
        var nonce = new byte[NonceSize];
        try
        {
            using var cipher = new AesGcm(key, TagSize);
            var currentLength = await ReadFullAsync(source, current, cancellationToken);
            long total = 0;
            ulong index = 0;
            while (true)
            {
                // Read ahead: a block is the last one when nothing follows it.
                var nextLength = currentLength == ChunkSize
                    ? await ReadFullAsync(source, next, cancellationToken)
                    : 0;
                var last = nextLength == 0;
                Nonce(nonce, index, last);
                cipher.Encrypt(
                    nonce,
                    current.AsSpan(0, currentLength),
                    sealedBlock.AsSpan(0, currentLength),
                    sealedBlock.AsSpan(currentLength, TagSize),
                    associatedData);
                plaintextHash?.AppendData(current, 0, currentLength);
                await destination.WriteAsync(sealedBlock.AsMemory(0, currentLength + TagSize), cancellationToken);
                total += currentLength;
                if (last)
                {
                    return total;
                }

                (current, next) = (next, current);
                currentLength = nextLength;
                index++;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(current);
            CryptographicOperations.ZeroMemory(next);
            CryptographicOperations.ZeroMemory(sealedBlock);
        }
    }

    /// <summary>
    /// Decrypts <paramref name="source"/> into <paramref name="destination"/>
    /// block by block. Throws <see cref="CryptographicException"/> as soon as
    /// a block does not open or the stream does not end where its last block
    /// says; what was written up to then must be thrown away. Returns the
    /// plaintext length.
    /// </summary>
    public static async Task<long> DecryptAsync(
        Stream source,
        Stream destination,
        byte[] key,
        byte[] associatedData,
        IncrementalHash? plaintextHash = null,
        CancellationToken cancellationToken = default)
    {
        using var reader = new Reader(source, key, associatedData);
        long total = 0;
        while (await reader.ReadBlockAsync(cancellationToken) is { Length: > 0 } block)
        {
            plaintextHash?.AppendData(block.Span);
            await destination.WriteAsync(block, cancellationToken);
            total += block.Length;
        }

        return total;
    }

    /// <summary>
    /// Reads an encrypted stream block by block: each block is checked before
    /// it is handed out, so a caller can try a key on the first block before
    /// writing anything.
    /// </summary>
    public sealed class Reader : IDisposable
    {
        private readonly Stream _source;
        private readonly AesGcm _cipher;
        private readonly byte[] _associatedData;
        private byte[] _current = new byte[ChunkSize + TagSize];
        private byte[] _next = new byte[ChunkSize + TagSize];
        private readonly byte[] _plaintext = new byte[ChunkSize];
        private readonly byte[] _nonce = new byte[NonceSize];
        private int _currentLength = -1;
        private ulong _index;
        private bool _done;

        public Reader(Stream source, byte[] key, byte[] associatedData)
        {
            if (key.Length != KeySize)
            {
                throw new CryptographicException("The key must be 32 bytes.");
            }

            _source = source;
            _associatedData = associatedData;
            _cipher = new AesGcm(key, TagSize);
        }

        /// <summary>The next block's plaintext; empty once the last block was read.</summary>
        public async Task<ReadOnlyMemory<byte>> ReadBlockAsync(CancellationToken cancellationToken = default)
        {
            if (_done)
            {
                return ReadOnlyMemory<byte>.Empty;
            }

            if (_currentLength < 0)
            {
                _currentLength = await ReadFullAsync(_source, _current, cancellationToken);
            }

            if (_currentLength < TagSize)
            {
                throw new CryptographicException("The encrypted stream ends inside a block.");
            }

            // Read ahead: the block is the last one when nothing follows it.
            var nextLength = _currentLength == _current.Length
                ? await ReadFullAsync(_source, _next, cancellationToken)
                : 0;
            var last = nextLength == 0;
            var length = _currentLength - TagSize;
            Nonce(_nonce, _index, last);
            try
            {
                _cipher.Decrypt(
                    _nonce,
                    _current.AsSpan(0, length),
                    _current.AsSpan(length, TagSize),
                    _plaintext.AsSpan(0, length),
                    _associatedData);
            }
            catch (AuthenticationTagMismatchException exception)
            {
                throw new CryptographicException("A block of the encrypted stream does not open.", exception);
            }

            if (last)
            {
                _done = true;
                if (length == 0)
                {
                    // An empty stream: its one block holds only the tag.
                    return ReadOnlyMemory<byte>.Empty;
                }
            }
            else
            {
                (_current, _next) = (_next, _current);
                _currentLength = nextLength;
                _index++;
            }

            return _plaintext.AsMemory(0, length);
        }

        public void Dispose()
        {
            _cipher.Dispose();
            CryptographicOperations.ZeroMemory(_plaintext);
            CryptographicOperations.ZeroMemory(_current);
            CryptographicOperations.ZeroMemory(_next);
        }
    }

    /// <summary>Block number (8 bytes, big-endian) and whether it is the last block.</summary>
    private static void Nonce(Span<byte> nonce, ulong index, bool last)
    {
        nonce.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[3..11], index);
        nonce[11] = last ? (byte)1 : (byte)0;
    }

    /// <summary>Reads until <paramref name="buffer"/> is full or the stream ends.</summary>
    private static async Task<int> ReadFullAsync(Stream source, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await source.ReadAsync(buffer[total..], cancellationToken);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}

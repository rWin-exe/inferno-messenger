using System.Security.Cryptography;
using Inferno.Shared.Crypto;

namespace Inferno.Server.Services;

/// <summary>
/// The format of attachment files on the server's disk. Files are encrypted
/// and decrypted as streams, so neither a file nor its encrypted form is
/// ever whole in memory.
/// </summary>
/// <remarks>
/// Layout: <c>INFATT02</c>, a random 32-byte salt, then the file in blocks
/// of <see cref="ChunkedAead"/> with the magic as associated data. Each file
/// has a key of its own, HKDF-SHA256 of the key ring's key and the file's
/// salt: <see cref="ChunkedAead"/> takes its nonces from the block numbers,
/// so a key must never encrypt a second file.
/// </remarks>
internal static class AttachmentAtRestCrypto
{
    private const int SaltSize = 32;
    private static readonly byte[] Magic = "INFATT02"u8.ToArray();
    private static readonly byte[] KeyInfo = "inferno-attachment-at-rest"u8.ToArray();

    /// <summary>The magic and the salt in front of the first block.</summary>
    public static int HeaderLength => Magic.Length + SaltSize;

    /// <summary>
    /// Encrypts <paramref name="plaintext"/> until its end into
    /// <paramref name="destination"/> under a new file key derived from
    /// <paramref name="ringKey"/>. Returns the plaintext length;
    /// <paramref name="plaintextHash"/>, when given, sees every plaintext byte.
    /// </summary>
    public static async Task<long> EncryptAsync(
        Stream plaintext,
        Stream destination,
        byte[] ringKey,
        IncrementalHash? plaintextHash,
        CancellationToken cancellationToken)
    {
        var header = new byte[HeaderLength];
        Magic.CopyTo(header, 0);
        RandomNumberGenerator.Fill(header.AsSpan(Magic.Length));
        var key = FileKey(ringKey, header.AsSpan(Magic.Length));
        try
        {
            await destination.WriteAsync(header, cancellationToken);
            return await ChunkedAead.EncryptAsync(plaintext, destination, key, Magic, plaintextHash, cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// Opens a stored file for reading its plaintext. Each of
    /// <paramref name="ringKeys"/> is tried on the first block, so nothing is
    /// handed out before the key that fits is known; the rest of the file is
    /// read with that key. <paramref name="stored"/> must be seekable and
    /// stays the caller's.
    /// </summary>
    /// <exception cref="CryptographicException">
    /// The file is not in this format, or no key of the ring opens it.
    /// </exception>
    public static async Task<PlaintextStream> OpenAsync(
        Stream stored,
        IReadOnlyList<byte[]> ringKeys,
        CancellationToken cancellationToken)
    {
        var header = new byte[HeaderLength];
        var read = await stored.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken);
        if (read < header.Length || !header.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            throw new CryptographicException("The file is not an encrypted attachment.");
        }

        var salt = header[Magic.Length..];
        foreach (var ringKey in ringKeys)
        {
            stored.Position = HeaderLength;
            var blocks = OpenBlocks(stored, ringKey, salt);
            try
            {
                var first = await blocks.ReadBlockAsync(cancellationToken);
                return new PlaintextStream(blocks, first);
            }
            catch (CryptographicException)
            {
                // Written with another key of the ring, or with none of them.
                blocks.Dispose();
            }
            catch
            {
                blocks.Dispose();
                throw;
            }
        }

        throw new CryptographicException("No key of the key ring opens the attachment.");
    }

    private static ChunkedAead.Reader OpenBlocks(Stream stored, byte[] ringKey, byte[] salt)
    {
        var key = FileKey(ringKey, salt);
        try
        {
            // The reader's cipher keeps a copy of its own.
            return new ChunkedAead.Reader(stored, key, Magic);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] FileKey(byte[] ringKey, ReadOnlySpan<byte> salt)
    {
        var key = new byte[ChunkedAead.KeySize];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, ringKey, key, salt, KeyInfo);
        return key;
    }

    /// <summary>
    /// The plaintext of a stored attachment, decrypted as it is read. Each
    /// block is checked before any of it is handed out; a block that does
    /// not open throws <see cref="CryptographicException"/>, and what was
    /// read before it is not to be used. Reads are asynchronous only.
    /// </summary>
    public sealed class PlaintextStream : Stream
    {
        private readonly ChunkedAead.Reader _blocks;
        private ReadOnlyMemory<byte> _block;

        internal PlaintextStream(ChunkedAead.Reader blocks, ReadOnlyMemory<byte> first)
        {
            _blocks = blocks;
            _block = first;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        /// <summary>
        /// What is left of the current block, or the next block; empty at
        /// the end. Valid until the next read.
        /// </summary>
        public async ValueTask<ReadOnlyMemory<byte>> ReadBlockAsync(CancellationToken cancellationToken = default)
        {
            var block = _block.IsEmpty ? await _blocks.ReadBlockAsync(cancellationToken) : _block;
            _block = ReadOnlyMemory<byte>.Empty;
            return block;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_block.IsEmpty)
            {
                _block = await _blocks.ReadBlockAsync(cancellationToken);
            }

            var count = Math.Min(buffer.Length, _block.Length);
            _block[..count].CopyTo(buffer);
            _block = _block[count..];
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _blocks.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

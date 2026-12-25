using System.Security.Cryptography;
using Inferno.Server.Endpoints;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class SteadyDownloadTests
{
    /// <summary>The blocks a stored attachment is decrypted in.</summary>
    private const int BlockSize = ChunkedAead.ChunkSize;

    [Fact]
    public async Task A_reader_that_keeps_up_gets_the_whole_file()
    {
        var content = Enumerable.Range(0, (BlockSize * 3) + 17).Select(index => (byte)index).ToArray();
        using var body = new MemoryStream();

        var completed = await SteadyDownloadResult.WriteAsync(
            body,
            Blocks(content),
            SteadyDownloadResult.MinBytesPerSecond,
            SteadyDownloadResult.Grace,
            TimeProvider.System,
            CancellationToken.None);

        Assert.True(completed);
        Assert.Equal(content, body.ToArray());
    }

    [Fact]
    public async Task A_reader_that_stops_taking_data_is_given_up()
    {
        // The reader takes the first block, then nothing (an HTTP/2 stream
        // whose window is never opened again).
        var body = new StallingBody(acceptBytes: BlockSize);
        var content = new byte[BlockSize * 4];

        var started = DateTimeOffset.UtcNow;
        var completed = await SteadyDownloadResult.WriteAsync(
            body,
            Blocks(content),
            minBytesPerSecond: 1024 * 1024,
            grace: TimeSpan.FromMilliseconds(300),
            TimeProvider.System,
            CancellationToken.None);

        Assert.False(completed);
        Assert.Equal(BlockSize, body.Accepted);
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_request_that_ends_is_not_reported_as_a_slow_reader()
    {
        var body = new StallingBody(acceptBytes: 0);
        using var aborted = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SteadyDownloadResult.WriteAsync(
            body,
            Blocks(new byte[BlockSize]),
            SteadyDownloadResult.MinBytesPerSecond,
            TimeSpan.FromSeconds(30),
            TimeProvider.System,
            aborted.Token));
    }

    [Fact]
    public async Task A_block_that_cannot_be_read_ends_the_write_with_its_error()
    {
        // What a stored file that does not match its upload looks like here:
        // the blocks before it went out, the failure ends the write.
        using var body = new MemoryStream();

        await Assert.ThrowsAsync<CryptographicException>(() => SteadyDownloadResult.WriteAsync(
            body,
            FailingAfter(Blocks(new byte[BlockSize * 2])),
            SteadyDownloadResult.MinBytesPerSecond,
            SteadyDownloadResult.Grace,
            TimeProvider.System,
            CancellationToken.None));
        Assert.Equal(BlockSize * 2, body.Length);
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Blocks(byte[] content)
    {
        for (var offset = 0; offset < content.Length; offset += BlockSize)
        {
            await Task.Yield();
            yield return content.AsMemory(offset, Math.Min(BlockSize, content.Length - offset));
        }
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> FailingAfter(IAsyncEnumerable<ReadOnlyMemory<byte>> blocks)
    {
        await foreach (var block in blocks)
        {
            yield return block;
        }

        throw new CryptographicException("The file does not match.");
    }

    private sealed class StallingBody(int acceptBytes) : Stream
    {
        public int Accepted { get; private set; }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Accepted + buffer.Length <= acceptBytes)
            {
                Accepted += buffer.Length;
                return;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

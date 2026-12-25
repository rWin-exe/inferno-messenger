using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Configuration;
using Inferno.Server.Services;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// What the scanner does when clamd gives no verdict. The real daemon is
/// exercised in the integration tests (ClamAvIntegrationTests); these use a
/// stand-in that speaks INSTREAM so they run on every platform.
/// </summary>
public sealed class ClamAvScannerPolicyTests
{
    private static readonly byte[] File = Encoding.ASCII.GetBytes("a small attachment");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_Unreachable_Clamd_Rejects_Only_When_A_Scan_Is_Required(bool requireScan)
    {
        var scanner = Scanner(UnusedPort(), requireScan);

        if (requireScan)
        {
            var exception = await Assert.ThrowsAsync<ChatException>(() => scanner.ScanAsync(new MemoryStream(File), CancellationToken.None));
            Assert.Equal("attachment_scan_failed", exception.Code);
        }
        else
        {
            await scanner.ScanAsync(new MemoryStream(File), CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_Error_Answer_Follows_RequireScan(bool requireScan)
    {
        // What clamd answers for a file above its StreamMaxLength. It used to
        // reject the upload even with RequireScan=false.
        using var clamd = new FakeClamd("INSTREAM size limit exceeded. ERROR");
        var scanner = Scanner(clamd.Port, requireScan);

        if (requireScan)
        {
            var exception = await Assert.ThrowsAsync<ChatException>(() => scanner.ScanAsync(new MemoryStream(File), CancellationToken.None));
            Assert.Equal("attachment_scan_failed", exception.Code);
        }
        else
        {
            await scanner.ScanAsync(new MemoryStream(File), CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_Clamd_That_Never_Answers_Fails_Closed_After_The_Timeout()
    {
        using var clamd = new FakeClamd(answer: null);
        var scanner = Scanner(clamd.Port, requireScan: true);

        var started = DateTimeOffset.UtcNow;
        var exception = await Assert.ThrowsAsync<ChatException>(() => scanner.ScanAsync(new MemoryStream(File), CancellationToken.None));

        Assert.Equal("attachment_scan_failed", exception.Code);
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_Finding_Is_Rejected_Even_When_A_Scan_Is_Not_Required()
    {
        using var clamd = new FakeClamd("stream: Some.Signature FOUND");
        var scanner = Scanner(clamd.Port, requireScan: false);

        var exception = await Assert.ThrowsAsync<ChatException>(() => scanner.ScanAsync(new MemoryStream(File), CancellationToken.None));
        Assert.Equal("attachment_infected", exception.Code);
        Assert.Equal(File, clamd.Received);
    }

    [Fact]
    public async Task A_Signature_Name_Containing_OK_Is_Still_A_Finding()
    {
        using var clamd = new FakeClamd("stream: Win.Trojan.OKAY-1 FOUND");
        var scanner = Scanner(clamd.Port, requireScan: true);

        var exception = await Assert.ThrowsAsync<ChatException>(() => scanner.ScanAsync(new MemoryStream(File), CancellationToken.None));
        Assert.Equal("attachment_infected", exception.Code);
    }

    [Fact]
    public async Task An_Upload_Reaches_Clamd_Whole_In_Chunks_As_It_Is_Read()
    {
        // Several chunks' worth, handed over in pieces that do not line up
        // with them (as the decrypted blocks of a stored upload).
        var content = RandomNumberGenerator.GetBytes((3 * 8192) + 100);
        using var clamd = new FakeClamd("stream: OK");
        var scanner = Scanner(clamd.Port, requireScan: true);

        await scanner.ScanAsync(new PieceStream(content, piece: 5000), CancellationToken.None);

        Assert.Equal(content, clamd.Received);
        Assert.Equal([8192, 8192, 8192, 100], clamd.Chunks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_Upload_That_Cannot_Be_Read_Fails_Whatever_RequireScan_Says(bool requireScan)
    {
        // Not a scanner that is unavailable: the upload itself is broken, and
        // it must not pass as "allowed without a scan".
        using var clamd = new FakeClamd("stream: OK");
        var scanner = Scanner(clamd.Port, requireScan);

        await Assert.ThrowsAsync<IOException>(() => scanner.ScanAsync(
            new PieceStream(new byte[20_000], piece: 8192, failAtEnd: true),
            CancellationToken.None));
    }

    [Fact]
    public async Task The_Server_Status_Shows_Whether_The_Scanner_Gives_Verdicts()
    {
        var jobs = new ServerJobStatus(TimeProvider.System);
        using var clamd = new FakeClamd("stream: OK");
        var unreachable = Scanner(UnusedPort(), requireScan: false, jobs);
        Assert.Equal(ServerJobStates.Pending, Job(jobs).State);

        await unreachable.ScanAsync(new MemoryStream(File), CancellationToken.None);
        Assert.Equal(ServerJobStates.Failing, Job(jobs).State);
        Assert.Equal(ServerJobFailures.ScannerUnreachable, Job(jobs).FailureCode);

        await Scanner(clamd.Port, requireScan: false, jobs).ScanAsync(new MemoryStream(File), CancellationToken.None);
        Assert.Equal(ServerJobStates.Ok, Job(jobs).State);

        using var refusing = new FakeClamd("INSTREAM size limit exceeded. ERROR");
        await Scanner(refusing.Port, requireScan: false, jobs).ScanAsync(new MemoryStream(File), CancellationToken.None);
        Assert.Equal(ServerJobFailures.ScannerError, Job(jobs).FailureCode);

        // Nothing configured, nothing required: there is no scanner to watch.
        var none = new ServerJobStatus(TimeProvider.System);
        _ = new ClamAvAttachmentScanner(new InfernoOptions(), none, NullLogger<ClamAvAttachmentScanner>.Instance);
        Assert.Empty(none.Snapshot());

        // Required without a host: every upload is refused from the start.
        var missing = new ServerJobStatus(TimeProvider.System);
        var required = new InfernoOptions();
        required.Attachments.RequireScan = true;
        _ = new ClamAvAttachmentScanner(required, missing, NullLogger<ClamAvAttachmentScanner>.Instance);
        Assert.Equal(ServerJobFailures.ScannerMissing, Job(missing).FailureCode);
    }

    private static ServerJobStatusDto Job(ServerJobStatus jobs) =>
        Assert.Single(jobs.Snapshot(), job => job.Id == ServerJobIds.MalwareScanner);

    private static ClamAvAttachmentScanner Scanner(int port, bool requireScan, ServerJobStatus? jobs = null) => new(
        new InfernoOptions
        {
            Attachments =
            {
                ClamAvHost = "127.0.0.1",
                ClamAvPort = port,
                RequireScan = requireScan,
                ScanTimeoutSeconds = 1
            }
        },
        jobs ?? new ServerJobStatus(TimeProvider.System),
        NullLogger<ClamAvAttachmentScanner>.Instance);

    private static int UnusedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>
    /// Hands out <paramref name="content"/> at most <paramref name="piece"/>
    /// bytes per read; then its end, or a read error.
    /// </summary>
    private sealed class PieceStream(byte[] content, int piece, bool failAtEnd = false) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (_position == content.Length && failAtEnd)
            {
                throw new IOException("The disk is gone.");
            }

            var count = Math.Min(Math.Min(piece, buffer.Length), content.Length - _position);
            content.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Reads one INSTREAM upload and sends a fixed answer (or none).</summary>
    private sealed class FakeClamd : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly MemoryStream _received = new();
        private readonly List<int> _chunks = [];

        public FakeClamd(string? answer)
        {
            _listener.Start();
            _ = ServeAsync(answer);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public byte[] Received
        {
            get
            {
                lock (_received)
                {
                    return _received.ToArray();
                }
            }
        }

        /// <summary>The length of each chunk, in order.</summary>
        public int[] Chunks
        {
            get
            {
                lock (_received)
                {
                    return [.. _chunks];
                }
            }
        }

        private async Task ServeAsync(string? answer)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                await using var stream = client.GetStream();
                var command = new byte[10];
                await stream.ReadExactlyAsync(command, _stop.Token);
                var length = new byte[4];
                while (true)
                {
                    await stream.ReadExactlyAsync(length, _stop.Token);
                    var size = BinaryPrimitives.ReadInt32BigEndian(length);
                    if (size == 0)
                    {
                        break;
                    }

                    var chunk = new byte[size];
                    await stream.ReadExactlyAsync(chunk, _stop.Token);
                    lock (_received)
                    {
                        _received.Write(chunk);
                        _chunks.Add(size);
                    }
                }

                if (answer is null)
                {
                    await Task.Delay(Timeout.Infinite, _stop.Token);
                }

                await stream.WriteAsync(Encoding.ASCII.GetBytes(answer + "\0"), _stop.Token);
            }
            catch (Exception)
            {
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }
}

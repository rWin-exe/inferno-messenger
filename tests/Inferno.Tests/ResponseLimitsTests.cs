using System.Net;
using Inferno.Client.Services;
using Xunit;

namespace Inferno.Tests;

public sealed class ResponseLimitsTests
{
    [Fact]
    public async Task A_body_within_the_limit_is_read_in_full()
    {
        using var response = Respond(new MemoryStream(new byte[1000]), announce: true);

        var bytes = await ResponseLimits.ReadBytesAsync(response, 1000, CancellationToken.None);

        Assert.Equal(1000, bytes.Length);
    }

    [Fact]
    public async Task An_announced_length_over_the_limit_is_refused_before_reading()
    {
        var body = new TrackingStream(new MemoryStream(new byte[2000]));
        using var response = Respond(body, announce: true);

        var refused = await Assert.ThrowsAsync<ApiException>(() =>
            ResponseLimits.OpenAsync(response, 1000, CancellationToken.None));

        Assert.Equal("response_too_large", refused.Code);
        Assert.Equal(0, body.BytesRead);
    }

    [Fact]
    public async Task A_body_without_length_stops_at_the_limit()
    {
        // Chunked: nothing announced, so the count decides.
        var body = new TrackingStream(new MemoryStream(new byte[1024 * 1024]));
        using var response = Respond(body, announce: false);

        var refused = await Assert.ThrowsAsync<ApiException>(() =>
            ResponseLimits.ReadBytesAsync(response, 64 * 1024, CancellationToken.None));

        Assert.Equal("response_too_large", refused.Code);
        Assert.True(body.BytesRead < 1024 * 1024);
    }

    [Fact]
    public async Task A_body_that_stops_sending_times_out()
    {
        using var response = Respond(new StallingStream(prefix: 10), announce: false);

        await Assert.ThrowsAsync<TimeoutException>(() => ResponseLimits.ReadBytesAsync(
            response,
            1000,
            CancellationToken.None,
            TimeSpan.FromMilliseconds(200)));
    }

    [Fact]
    public async Task Cancelling_the_caller_is_not_reported_as_a_timeout()
    {
        using var response = Respond(new StallingStream(prefix: 0), announce: false);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ResponseLimits.ReadBytesAsync(
            response,
            1000,
            cancel.Token,
            TimeSpan.FromSeconds(30)));

        Assert.IsNotType<TimeoutException>(exception);
    }

    [Fact]
    public void A_timeout_reads_as_a_slow_server()
    {
        Assert.Equal(
            ErrorMessages.For(new TaskCanceledException()),
            ErrorMessages.For(new TimeoutException()));
    }

    private static HttpResponseMessage Respond(Stream body, bool announce)
    {
        var content = new StreamContent(body);
        if (announce)
        {
            content.Headers.ContentLength = body.Length;
        }

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class TrackingStream(Stream inner) : Stream
    {
        public long BytesRead { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => BytesRead;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            BytesRead += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            BytesRead += read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Sends a few bytes, then nothing until the read is cancelled.</summary>
    private sealed class StallingStream(int prefix) : Stream
    {
        private int _remaining = prefix;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining > 0)
            {
                var count = Math.Min(_remaining, buffer.Length);
                buffer.Span[..count].Clear();
                _remaining -= count;
                return count;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

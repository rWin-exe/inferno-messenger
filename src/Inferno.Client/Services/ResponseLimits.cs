namespace Inferno.Client.Services;

/// <summary>
/// Bounds for reading response bodies. Requests are sent with
/// <see cref="System.Net.Http.HttpCompletionOption.ResponseHeadersRead"/>,
/// so <see cref="System.Net.Http.HttpClient.Timeout"/> ends once the headers
/// are in: a server (or a connection) that stopped sending in the middle of a
/// body kept a download or a page load waiting for good, and a body was read
/// into memory whatever its size.
/// </summary>
internal static class ResponseLimits
{
    /// <summary>
    /// Largest JSON response. The largest real ones (a history page of 200
    /// encrypted messages, member and device lists of a big server) stay well
    /// below a few megabytes.
    /// </summary>
    public const long MaxJsonBytes = 32L * 1024 * 1024;

    /// <summary>Largest error body read for its code and detail.</summary>
    public const long MaxErrorBytes = 64 * 1024;

    /// <summary>The server accepts screen frames up to 2 MiB.</summary>
    public const long MaxScreenFrameBytes = 4L * 1024 * 1024;

    /// <summary>
    /// Largest attachment when the server's limit is not known (the highest
    /// value a server can be configured with).
    /// </summary>
    public const long MaxAttachmentBytes = Inferno.Shared.InfernoLimits.MaxAttachmentBytesLimit;

    /// <summary>How long a body may send nothing before the read is given up.</summary>
    public static readonly TimeSpan ReadIdleTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Opens the body of <paramref name="response"/> for reading at most
    /// <paramref name="maxBytes"/>, each read waiting at most
    /// <paramref name="idleTimeout"/> (default <see cref="ReadIdleTimeout"/>).
    /// </summary>
    /// <exception cref="ApiException">The announced length is over the limit.</exception>
    public static async Task<Stream> OpenAsync(
        HttpResponseMessage response,
        long maxBytes,
        CancellationToken cancellationToken,
        TimeSpan? idleTimeout = null)
    {
        if (response.Content.Headers.ContentLength is { } announced && announced > maxBytes)
        {
            throw TooLarge(maxBytes);
        }

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return new BoundedReadStream(stream, maxBytes, idleTimeout ?? ReadIdleTimeout);
    }

    /// <summary>Reads the whole body into memory within the same bounds.</summary>
    public static async Task<byte[]> ReadBytesAsync(
        HttpResponseMessage response,
        long maxBytes,
        CancellationToken cancellationToken,
        TimeSpan? idleTimeout = null)
    {
        await using var stream = await OpenAsync(response, maxBytes, cancellationToken, idleTimeout);
        var capacity = response.Content.Headers.ContentLength is { } length ? (int)Math.Min(length, maxBytes) : 0;
        using var buffer = new MemoryStream(capacity);
        await stream.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }

    internal static ApiException TooLarge(long maxBytes) => new(
        502,
        "response_too_large",
        $"The response is larger than {maxBytes} bytes.");
}

/// <summary>
/// A read-only view of a response body that fails once more than a limit has
/// arrived, or when a single read waits longer than the idle timeout.
/// </summary>
internal sealed class BoundedReadStream(Stream inner, long maxBytes, TimeSpan idleTimeout) : Stream
{
    private long _total;

    public long BytesRead => _total;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => _total;
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idle.CancelAfter(idleTimeout);
        int read;
        try
        {
            read = await inner.ReadAsync(buffer, idle.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"No data arrived for {idleTimeout.TotalSeconds:0} seconds.");
        }

        Count(read);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <summary>
    /// Synchronous reads have no way to give up on a silent server; they
    /// only keep the size bound. Nothing in the client reads bodies this way.
    /// </summary>
    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        Count(read);
        return read;
    }

    private void Count(int read)
    {
        _total += read;
        if (_total > maxBytes)
        {
            throw ResponseLimits.TooLarge(maxBytes);
        }
    }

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
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync();
        await base.DisposeAsync();
    }
}

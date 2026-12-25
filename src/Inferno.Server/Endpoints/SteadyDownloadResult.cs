using System.Security.Cryptography;
using Microsoft.Net.Http.Headers;
using Inferno.Server.Services;

namespace Inferno.Server.Endpoints;

/// <summary>
/// Sends an attachment block by block as it is decrypted, and gives up on a
/// reader that falls behind a minimum rate: until the client has read it, a
/// download holds its stored file open and its block buffers. Kestrel
/// enforces a minimum response rate per request only for HTTP/1.1; over
/// HTTP/2 a reader that stopped taking data held them for as long as the
/// connection lived.
/// </summary>
public sealed class SteadyDownloadResult(AttachmentDownload download) : IResult
{
    /// <summary>The slowest average rate a download may run at.</summary>
    public const long MinBytesPerSecond = 16 * 1024;

    /// <summary>Time a download gets on top of the minimum rate (start-up, a brief stall).</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(10);

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        var response = httpContext.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = download.ContentType;
        response.ContentLength = download.Size;
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(download.FileName);
        response.Headers.ContentDisposition = disposition.ToString();

        var logger = httpContext.RequestServices.GetService<ILogger<SteadyDownloadResult>>();
        bool completed;
        try
        {
            completed = await WriteAsync(
                response.Body,
                download.ReadBlocksAsync(),
                MinBytesPerSecond,
                Grace,
                httpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System,
                httpContext.RequestAborted);
        }
        catch (CryptographicException exception)
        {
            // The stored file was damaged or swapped for another one. Its last
            // block was held back, so the response ends short of the length
            // it announced (or before it started): the client cannot take
            // what it got for the whole file.
            logger?.LogError(
                exception,
                "Attachment {AttachmentId} does not match what was uploaded; its download was cut off.",
                download.AttachmentId);
            httpContext.Abort();
            return;
        }

        if (!completed && !httpContext.RequestAborted.IsCancellationRequested)
        {
            logger?.LogInformation(
                "Ended a download of {Size} bytes that was read slower than {Rate} B/s.",
                download.Size,
                MinBytesPerSecond);

            // Resets the stream (HTTP/2) or closes the connection (HTTP/1.1);
            // the stored file is closed with the response.
            httpContext.Abort();
        }
    }

    /// <summary>
    /// Writes <paramref name="blocks"/> to <paramref name="body"/>. The block
    /// that ends at byte <c>n</c> must be handed over within
    /// <paramref name="grace"/> plus the time <c>n</c> bytes take at
    /// <paramref name="minBytesPerSecond"/>.
    /// </summary>
    /// <returns>False when the reader fell behind and the write was given up.</returns>
    internal static async Task<bool> WriteAsync(
        Stream body,
        IAsyncEnumerable<ReadOnlyMemory<byte>> blocks,
        long minBytesPerSecond,
        TimeSpan grace,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var started = timeProvider.GetTimestamp();
        long sent = 0;
        await foreach (var block in blocks.WithCancellation(cancellationToken))
        {
            sent += block.Length;
            var allowed = grace + TimeSpan.FromSeconds((double)sent / minBytesPerSecond);
            var left = allowed - timeProvider.GetElapsedTime(started);
            if (left <= TimeSpan.Zero)
            {
                return false;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(left);
            try
            {
                await body.WriteAsync(block, deadline.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(grace);
            await body.FlushAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        return true;
    }
}
